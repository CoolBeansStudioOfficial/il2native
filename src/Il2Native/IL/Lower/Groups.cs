#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// Cycle groups, the run-time fallback (ported from the operation-tree front end's
// RuntimeGen.EmitArenaSupport and Arenas.Resolve). Lowering reads the round's IGroupFacts (Memory/StoreKinds.cs): a
// store into an Inside slot is Rt.ArenaLink(value, container, slot), the store, then Rt.ArenaUnlink(old, container,
// slot); a store through an address that can land in one goes through "arena.link at"/"arena.unlink at" (the runtime
// finds the slot's object, Rt.SlotOwner). Everything else stays as it was. Once the program is lowered, and only when
// some type is cycle-capable (a program with no groups pays nothing and is byte for byte as before):
//   - rt.retain and rt.release count a member (a count word below -1, -(outside count + 2)) on its arena: the first
//     outside reference and the last go to Rt.ArenaRetain and Rt.ArenaRelease, the others change the word;
//   - Rt.AllocObject gives a cycle-capable type's object the arena prefix (Rt.AllocObjectArena), and its destroy
//     case frees it with Rt.FreeObjectArena;
//   - each cycle-capable type gets arena.clear (its references released: the finalizer is not run, a group runs its
//     members' finalizers first, Rt.FinPhase), arena.free, arena.visit (Rt.ArenaVisit on each Inside slot),
//     arena.is_slot (whether an offset is an Inside slot: 1, or 2 for an array's element), and arena.finalize when it
//     has a finalizer (GC.SuppressFinalize and the finalized bit as in a single object's destruction, the count raised
//     by 0x40000000 while it runs, so the group's look at the counts afterwards sees what the finalizer stored);
//   - the dispatchers the runtime calls (Rt.ArenaClearObject and the rest) switch on the type id; Rt.SccOf,
//     Rt.ArenaFinType and Rt.ArenaSlots are tables by type id;
//   - Array.Copy and Array.Clear of a cycle-capable array go element by element (Rt.ArenaArrayCopy, ArenaArrayClear),
//     and so do block moves of references (Rt.MoveRefs: Rt.ArenaMove).
// IL2NATIVE_NO_GROUPS=1: no type is cycle-capable (StoreKinds.Off).
// The owner rulings (5.4, Q1-Q2): the run-time owner-chain walk (Rt.OnChainOwned) and the drop check (Rt.Dropped)
// are off in the IL front end (Rt.NoOwnedChain and Rt.NoDropCheck read 1; IL2NATIVE_OWNED_CHAIN=1 and
// IL2NATIVE_DROP_CHECK=1 turn them on, for measurement only). A group is freed when its last outside reference goes.
public sealed partial class IlCompiler
{
    IGroupFacts? _groups;

    /// <summary>The round's cycle-group facts (made once from the round's solution).</summary>
    internal IGroupFacts Groups => _groups ??= MakeGroups();

    IGroupFacts MakeGroups()
    {
        // (a core library without the group fallback, the tests' stub CoreLib: no groups, cycles leak as before)
        if (Solution == null || TryCoreMethod("Il2Native.Runtime", "Rt", "ArenaLink") == null) return StoreKinds.For(null, []);
        return StoreKinds.For(Solution, Solution.Constructed);
    }

    LowFunction ArenaRt(string name) => FunctionFor(CoreMethod("Il2Native.Runtime", "Rt", name));

    /// <summary>Rt's method's function when it is made already, looked up with no ask noted (ArenaRt notes the ask).</summary>
    LowFunction? PeekRt(string name)
    {
        var t = _ctx.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes("Il2Native.Runtime"), System.Text.Encoding.UTF8.GetBytes("Rt"), throwIfNotFound: false);
        var r = t?.GetMethods().FirstOrDefault(m => m.GetName() == name);
        return r != null && _functions.TryGetValue(r, out var f) ? f : null;
    }

    /// <summary>Rt.ArenaLink(value, container, slot) -> value and Rt.ArenaUnlink(old, container, slot).</summary>
    internal LowFunction ArenaLinkFn => ArenaRt("ArenaLink");
    /// <summary>IL2NATIVE_MEMSTATS=1: the sites of the links, numbered, for the report of the arena merges (Rt.LinkSite); the compiler
    /// writes them to IL2NATIVE_LINKSITES (a text file: number, tab, method, the store).</summary>
    readonly List<string> _linkSites = new();
    internal int LinkSite(string description) => StandInt(new object(), () => { _linkSites.Add(description); return _linkSites.Count; }); // (in a job: numbered at the join, in the job's order)
    internal LowFunction LinkSiteFn => ArenaRt("LinkSite");
    void WriteLinkSites()
    {
        if (Environment.GetEnvironmentVariable("IL2NATIVE_LINKSITES") is { Length: > 0 } p) System.IO.File.WriteAllLines(p, _linkSites.Select((d, i) => (i + 1) + "\t" + d));
    }
    internal LowFunction ArenaUnlinkFn => ArenaRt("ArenaUnlink");
    internal LowFunction ArenaPinFn => ArenaRt("ArenaPin");
    /// <summary>A static readonly array of objects that can be on a cycle: its elements, as stored, are pinned too.</summary>
    internal bool PinsStaticElements(FieldDesc f) =>
        f.IsInitOnly && Groups.Any && f.FieldType is ArrayType { IsSzArray: true } at && Kinds.Of(at.ElementType) == VK.Ref && Groups.AddressStoreMayLink(at.ElementType);
    internal LowFunction ArenaPinElementsFn => ArenaRt("ArenaPinElements");
    /// <summary>A store into a container the analysis proved fresh (StoreKind.Fresh): a plain counted store while the
    /// container is a plain object, else the general link (Rt.ArenaLinkFresh, ArenaUnlinkFresh).</summary>
    internal LowFunction ArenaLinkFreshFn => ArenaRt("ArenaLinkFresh");
    internal LowFunction ArenaUnlinkFreshFn => ArenaRt("ArenaUnlinkFresh");

    /// <summary>A store into this static pins its object (Rt.ArenaPin): a static readonly field that can hold a
    /// cycle-capable type.</summary>
    internal bool PinsStatic(FieldDesc f) =>
        f.IsInitOnly && Kinds.Of(f.FieldType) == VK.Ref && Groups.Any && Groups.AddressStoreMayLink(f.FieldType);

    LowFunction? _linkAt, _unlinkAt, _sccOfFn, _localTypeFn, _finTypeFn, _slotsFn, _clearDisp, _finDisp, _freeDisp, _visitDisp, _isSlotDisp, _weakAnyFn, _weakDyingFn;

    /// <summary>(value, slot address) -> value: a store through an address, linked when the slot is an Inside slot of a
    /// member (below the heap, a static's or the stack's: no object's).</summary>
    internal LowFunction LinkAtFn
    {
        get
        {
            if (_linkAt != null) return _linkAt;
            if (InJob) return StandFn("arena.link at", "arena.link at", new LowSig([VK.I32, VK.I32], [VK.I32]), () => LinkAtFn); // (at the join)
            _linkAt = Module.AddFunction("arena.link at", new LowSig([VK.I32, VK.I32], [VK.I32]));
            var e = new LowBuilder(_linkAt);
            e.Get(1); e.I32Addr(new LateAddr(() => _heapBase)); e.Op(LOp.I32LtU);
            e.If(); e.Get(0); e.Return(); e.End();
            e.Get(0); e.Get(1); e.Call(ArenaRt("ArenaLinkAt"));
            return _linkAt;
        }
    }

    /// <summary>(old, slot address): the old value of a store through an address let go (after LinkAtFn).</summary>
    internal LowFunction UnlinkAtFn
    {
        get
        {
            if (_unlinkAt != null) return _unlinkAt;
            if (InJob) return StandFn("arena.unlink at", "arena.unlink at", new LowSig([VK.I32, VK.I32], []), () => UnlinkAtFn); // (at the join)
            _unlinkAt = Module.AddFunction("arena.unlink at", new LowSig([VK.I32, VK.I32], []));
            var e = new LowBuilder(_unlinkAt);
            e.Get(1); e.I32Addr(new LateAddr(() => _heapBase)); e.Op(LOp.I32LtU);
            e.If(); e.Get(0); e.Call(Rt.Release); e.Return(); e.End();
            e.Get(0); e.Get(1); e.Call(ArenaRt("ArenaUnlinkAt"));
            return _unlinkAt;
        }
    }

    static readonly LowSig s_i_i = new([VK.I32], [VK.I32]), s_i_v = new([VK.I32], []), s_ii_i = new([VK.I32, VK.I32], [VK.I32]);
    // (in a job: a stand-in, made at the join; the field is read by EmitGroupsLate after the jobs)
    LowFunction LateFn(ref LowFunction? f, string name, LowSig t)
    {
        if (f != null || !InJob) return f ??= Module.AddFunction(name, t);
        return StandFn(("late fn", name), name, t, () => LateFnByName(name, t));
    }
    LowFunction LateFnByName(string name, LowSig t) => name switch
    {
        "rt.scc_of" => LateFn(ref _sccOfFn, name, t),
        "rt.group_local_type" => LateFn(ref _localTypeFn, name, t),
        "rt.arena_fin_type" => LateFn(ref _finTypeFn, name, t),
        "rt.arena_slots" => LateFn(ref _slotsFn, name, t),
        "rt.arena_clear" => LateFn(ref _clearDisp, name, t),
        "rt.arena_finalize" => LateFn(ref _finDisp, name, t),
        "rt.arena_free" => LateFn(ref _freeDisp, name, t),
        "rt.arena_visit" => LateFn(ref _visitDisp, name, t),
        "rt.arena_is_slot" => LateFn(ref _isSlotDisp, name, t),
        "rt.weak_any" => LateFn(ref _weakAnyFn, name, t),
        "rt.weak_dying" => LateFn(ref _weakDyingFn, name, t),
        "rt.part_uoff" => LateFn(ref _partUOffFn, name, t),
        "rt.part_list_info" => LateFn(ref _partListInfoFn, name, t),
        _ => throw new InvalidOperationException("LateFn " + name),
    };

    /// <summary>The group intrinsics (Runtime.cs's arena block) when some type is cycle-capable; false: the caller's
    /// stub (no groups).</summary>
    bool TryGroupIntrinsic(LowBuilder e, string key)
    {
        if (!Groups.Any) return false;
        switch (key)
        {
            case "Rt.LinkAt": e.Call(LinkAtFn); return true;
            case "Rt.UnlinkAt": case "Rt.UnlinkKept": e.Call(UnlinkAtFn); return true;
            case "Rt.SccOf": e.Call(LateFn(ref _sccOfFn, "rt.scc_of", s_i_i)); return true;
            case "Rt.GroupLocalType": e.Call(LateFn(ref _localTypeFn, "rt.group_local_type", s_i_i)); return true;
            case "Rt.ArenaFinType": e.Call(LateFn(ref _finTypeFn, "rt.arena_fin_type", s_i_i)); return true;
            case "Rt.ArenaSlots": e.Call(LateFn(ref _slotsFn, "rt.arena_slots", s_i_i)); return true;
            case "Rt.ArenaClearObject": e.Call(LateFn(ref _clearDisp, "rt.arena_clear", s_i_v)); return true;
            case "Rt.ArenaFinalizeObject": e.Call(LateFn(ref _finDisp, "rt.arena_finalize", s_i_v)); return true;
            case "Rt.ArenaFreeObject": e.Call(LateFn(ref _freeDisp, "rt.arena_free", s_i_v)); return true;
            case "Rt.ArenaVisitObject": e.Call(LateFn(ref _visitDisp, "rt.arena_visit", s_i_v)); return true;
            case "Rt.ArenaIsSlot": e.Call(LateFn(ref _isSlotDisp, "rt.arena_is_slot", s_ii_i)); return true;
            case "Rt.MoveRefs":
                if (!Groups.AnyArray) return false;
                e.Call(ArenaRt("ArenaMove")); return true;
            case "Rt.LinkDependent": e.Call(ArenaRt("ArenaLinkDependent")); return true;
            case "Rt.UnlinkDependent": e.Call(ArenaRt("ArenaUnlinkDependent")); return true;
            case "Rt.WeakAny": e.Call(LateFn(ref _weakAnyFn, "rt.weak_any", new LowSig([], [VK.I32]))); return true;
            case "Rt.WeakDying": e.Call(LateFn(ref _weakDyingFn, "rt.weak_dying", s_i_v)); return true;
        }
        return false;
    }

    /// <summary>The runtime's group fallback compiled (ResolveDispatch's fixed point): true when anything new was queued.</summary>
    bool RequestGroupRuntime()
    {
        if (!Groups.Any) return false;
        bool any = false;
        if (!_groupRuntime)
        {
            _groupRuntime = true;
            foreach (var n in new[] { "ArenaRetain", "ArenaRelease", "AllocObjectArena", "FreeObjectArena", "ArenaVisit", "ArenaVisitElement", "ArenaArrayCopy", "ArenaArrayClear" })
                ArenaRt(n);
            any = true;
        }
        // (a ConditionalWeakTable whose key type is of a group: the keys' visits go through their dependents)
        // (dependent handles reached: by the reach phase, which sees WeakSlots.LinkDependent before the IR inliner
        // takes it into its callers)
        if (_visitDependents == null && DependentsReached() && Groups.CycleTypes.Any(Groups.VisitsDependents))
        {
            _visitDependents = FunctionFor(CoreMethod("Il2Native.Runtime", "WeakSlots", "VisitDependents"));
            any = true;
        }
        return any;
    }
    bool _groupRuntime;

    bool DependentsReached()
    {
        foreach (var name in new[] { "LinkDependent", "ExchangeDependent" })
            if (TryCoreMethod("Il2Native.Runtime", "WeakSlots", name) is { } m && (_functions.ContainsKey(m) || Solution?.Covers(m) == true)) return true;
        return false;
    }

    static bool SameLocals(List<VK> a, List<VK> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++) if (a[i] != b[i]) return false;
        return true;
    }

    /// <summary>The free of an object of type x by its destroy function.</summary>
    LowFunction FreeFor(TypeDesc x) => _groups is { Any: true } g && g.SccOf(x) != 0 ? ArenaRt("FreeObjectArena") : Rt.Free;

    /// <summary>The group parts of GenerateLate (types final): only when some type is cycle-capable.</summary>
    void EmitGroupsLate(Func<TypeDesc, int> final, int idCount)
    {
        // (the weak handles' hooks the runtime calls: the marks' when the program sets one)
        if (_weakAnyFn != null) { var e = new LowBuilder(_weakAnyFn); if (_marks) e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "ObjectMarks", "Any"))); else e.I32(0); }
        if (_weakDyingFn != null && _marks) { var e = new LowBuilder(_weakDyingFn); e.Get(0); e.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "ObjectMarks", "WeakDying"))); }
        if (_groups is not { Any: true } g) return;
        var cycle = _constructedOrder.Where(x => g.SccOf(x) != 0).ToList();
        RewriteCounts();
        var clear = new Dictionary<TypeDesc, LowFunction>();
        var free = new Dictionary<TypeDesc, LowFunction>();
        var visit = new Dictionary<TypeDesc, LowFunction>();
        var fin = new Dictionary<TypeDesc, LowFunction>();
        var isSlot = new Dictionary<TypeDesc, LowFunction>();
        // (a type's visit and is_slot bodies ask for no function to be made (their runtime helpers are made before, and looked up
        // here as they are): written on every core after the loop, each into its own functions, which the loop makes in its order
        // as before; the asks they would have made are made after, in the types' order. A universal or rank-generic layout's, and
        // every one where a helper is not made yet or the count notes are on, in the loop as before)
        var visitRt = new Dictionary<string, LowFunction>();
        foreach (var n in new[] { "ArenaVisit", "ArenaVisitElement" }) if (PeekRt(n) is { } rf) visitRt[n] = rf;
        bool defer = visitRt.Count == 2 && !(CountRc.On || CountRc.Sites != null);
        var deferred = new List<(TypeDesc X, LowFunction Visit, LowFunction IsSlot)>();
        foreach (var x in cycle)
        {
            var name = TypeName(x);
            if (FinalizerOf(x) is { } fm)
            {
                var f = Module.AddFunction("arena.finalize " + name, s_i_v);
                EmitArenaFinalize(new LowBuilder(f), fm);
                fin[x] = f;
            }
            var c = Module.AddFunction("arena.clear " + name, s_i_v);
            EmitArenaClear(new LowBuilder(c), x);
            clear[x] = c;
            var fr = Module.AddFunction("arena.free " + name, s_i_v);
            { var e = new LowBuilder(fr); e.Get(0); EmitObjectSize(e, x); e.Call(ArenaRt("FreeObjectArena")); }
            free[x] = fr;
            var v = Module.AddFunction("arena.visit " + name, s_i_v);
            visit[x] = v;
            if (defer && !IlContext.IsUniversalTemplate(x) && !IsUnivArray(x) && !(x is ArrayType ra && RankGeneric(ra)))
            {
                var ds = Module.AddFunction("arena.is_slot " + name, s_ii_i);
                isSlot[x] = ds;
                deferred.Add((x, v, ds));
                continue;
            }
            EmitArenaVisit(new LowBuilder(v), x, g);
            var s = Module.AddFunction("arena.is_slot " + name, s_ii_i);
            EmitArenaIsSlot(new LowBuilder(s), x, g);
            isSlot[x] = s;
        }
        var asked = new List<string>?[deferred.Count];
        Work.Each(deferred.Count, k =>
        {
            var (x, v, s) = deferred[k];
            int old = HashSeq.Seed(0x40000000 + (k << 8));
            try
            {
                EmitArenaVisit(new LowBuilder(v), x, g, n => { (asked[k] ??= []).Add(n); return visitRt[n]; });
                EmitArenaIsSlot(new LowBuilder(s), x, g);
            }
            finally { HashSeq.Restore(old); }
        }, per: 8);
        for (int k = 0; k < deferred.Count; k++)
            if (asked[k] is { } names)
                foreach (var n in names)
                    if (ArenaRt(n) != visitRt[n]) throw new InvalidOperationException($"groups late: {n} is not the function looked up for {deferred[k].X}");
        void Dispatch(LowFunction? fn, Dictionary<TypeDesc, LowFunction> per, bool withOffset = false)
        {
            if (fn == null) return;
            var e = new LowBuilder(fn);
            int tid = e.AddLocal(VK.I32);
            e.Get(0); e.Load(LOp.I32Load, 4); e.Set(tid);
            // (one case a type, by its final id: a br_table over the cycle-capable types, IdSwitch.cs, the chain of tests for
            // a few; an id with no case goes on to the default, 0 for is_slot. The rank-generic templates whose functions came out the same
            // (CanonicalArrays.cs) are one case, the one function called for all their ids)
            var cases = new List<(IReadOnlyCollection<int> Ids, Action Body)>(per.Count);
            var generic = new List<(LowFunction fn, List<int> ids)>();
            foreach (var (x, f) in per)
            {
                if (RankGeneric(x))
                {
                    bool joined = false;
                    foreach (var (g, ids) in generic) if (DispatchCases.Same(g, f)) { ids.Add(final(x)); joined = true; break; }
                    if (joined) continue;
                    var gids = new List<int> { final(x) };
                    generic.Add((f, gids));
                    cases.Add((gids, () => { e.Get(0); if (withOffset) e.Get(1); e.Call(f); e.Return(); }));
                    continue;
                }
                cases.Add((new[] { final(x) }, () => { e.Get(0); if (withOffset) e.Get(1); e.Call(f); e.Return(); }));
            }
            EmitIdSwitch(e, tid, cases, fn.Name);
            if (withOffset) e.I32(0);
        }
        // (the five dispatchers, each its own function, on every core: each reads the per-type functions above, made and written)
        var disps = new (LowFunction? Fn, Dictionary<TypeDesc, LowFunction> Per, bool Off)[]
            { (_clearDisp, clear, false), (_freeDisp, free, false), (_visitDisp, visit, false), (_finDisp, fin, false), (_isSlotDisp, isSlot, true) };
        if (CountRc.On || CountRc.Sites != null) foreach (var (fn, per, off) in disps) Dispatch(fn, per, off);
        else Work.Each(disps.Length, k =>
        {
            int old = HashSeq.Seed(0x50000000 + (k << 20));
            try { Dispatch(disps[k].Fn, disps[k].Per, disps[k].Off); }
            finally { HashSeq.Restore(old); }
        }, per: 1);
        IdTable(_sccOfFn, idCount, final, cycle, x => g.SccOf(x));
        if (_localTypeFn != null) { var localOf = LocalGroupComponents(g, cycle); IdTable(_localTypeFn, idCount, final, cycle, x => localOf.Contains(g.SccOf(x)) ? 1 : 0); }
        IdTable(_finTypeFn, idCount, final, cycle, x => fin.ContainsKey(x) ? 1 : 0);
        // (the slots a new object's links are read from as it joins, Rt.JoinFresh: a class whose Inside slots are at
        // most eight, each among the first fifteen words; 0 for an array and any other type, visited by its function)
        IdTable(_slotsFn, idCount, final, cycle, x =>
        {
            if (x is ArrayType) return 0;
            var offs = InsideOffsets(x, g).ToList();
            if (offs.Count == 0 || offs.Count > 8) return 0;
            int w = 0;
            for (int k = 0; k < offs.Count; k++)
            {
                int o = offs[k];
                if (o < 12 || o > 68 || (o & 3) != 0) return 0;
                w |= (((o - 12) >> 2) + 1) << (4 * k);
            }
            return w;
        });
    }

    /// <summary>The components (Rt.SccOf numbers) of cycle-capable types none of whose types may be reached by two threads (thread escape,
    /// by the types' site tokens): the arenas of such a component are made of objects one thread alone touches, so their stripe is
    /// LocalStripe and no lock is taken for them (GroupLocks.cs). The component is all of its types' answer: its arenas are made of
    /// objects of its types. None in a build without threads (nothing asks).</summary>
    HashSet<int> LocalGroupComponents(IGroupFacts g, List<TypeDesc> cycle)
    {
        var local = new HashSet<int>();
        if (!ThreadBuild || Solution is not { } sol) return local;
        var esc = sol.ThreadEscape;
        var shared = new HashSet<int>();
        bool trace = Environment.GetEnvironmentVariable("IL2NATIVE_IL_THREADS_TRACE") == "1";
        foreach (var t in cycle)
            if (g.SccOf(t) is var n and > 0)
            {
                local.Add(n);
                if (esc.MayShare(null, t)) { shared.Add(n); if (trace) Console.Error.WriteLine($"threads: the group {n} is shared: {t}"); }
            }
        local.ExceptWith(shared);
        if (trace) Console.Error.WriteLine($"threads: {local.Count} of {local.Count + shared.Count} cycle components local to one thread: " + string.Join(", ", cycle.Where(t => local.Contains(g.SccOf(t))).Take(20)));
        foreach (var t in cycle) esc.NoteGroupLocal(t, local.Contains(g.SccOf(t)));
        VerifyStaticLocal(local, cycle);
        return local;
    }

    /// <summary>A table by final type id (out of range: 0) as the function's body.</summary>
    void IdTable(LowFunction? fn, int idCount, Func<TypeDesc, int> final, List<TypeDesc> types, Func<TypeDesc, int> value)
    {
        if (fn == null) return;
        var bytes = new byte[idCount * 4];
        foreach (var x in types) BitConverter.GetBytes(value(x)).CopyTo(bytes, final(x) * 4);
        var blob = DataBlob(bytes, 4);
        var e = new LowBuilder(fn);
        e.Get(0); e.I32(idCount); e.Op(LOp.I32LtU);
        e.If(VK.I32);
        e.Get(0); e.I32(2); e.Op(LOp.I32Shl); e.I32Addr(blob); e.Op(LOp.I32Add); e.Load(LOp.I32Load);
        e.Else(); e.I32(0); e.End();
    }

    /// <summary>The offsets of a class's Inside slots, in field order.</summary>
    // ---- the universal template hooks: a universal template's object (Cell<__UniversalCanon>) has a layout made at run
    // time, so its arena functions are written from it (Lower/UniversalLowering.cs). Without Lower/Universal*.cs there is no implementation: never done.
    /// <summary>kind 0 clear, 1 visit, 2 is_slot, 3 object size: done when the universal part wrote the function's body for x.</summary>
    partial void UniversalArenaHook(int kind, LowBuilder e, TypeDesc x, IGroupFacts g, ref bool done);
    /// <summary>x is a universal template: its Inside slots are known at run time only, so none are listed here.</summary>
    static partial void UniversalTemplateHook(TypeDesc x, ref bool isTemplate);
    bool UniversalArena(int kind, LowBuilder e, TypeDesc x, IGroupFacts g) { bool done = false; UniversalArenaHook(kind, e, x, g, ref done); return done; }
    static bool UniversalTemplate(TypeDesc x) { bool t = false; UniversalTemplateHook(x, ref t); return t; }

    static IEnumerable<int> InsideOffsets(TypeDesc x, IGroupFacts g) => UniversalTemplate(x) ? [] : x.IsValueType
        // (a box: its struct's references, after the header)
        ? (g.IsInsideElements(x) ? ReferenceLeaves(x).Select(l => IlContext.ObjectHeader + l.Off) : [])
        : SimpleGroupsFields(x).Where(g.IsInsideField).SelectMany(f => Kinds.Of(f.FieldType) == VK.Ref
            ? [IlContext.FieldOffset(f)] : ReferenceLeaves(f.FieldType).Select(l => IlContext.FieldOffset(f) + l.Off));

    /// <summary>The references inside a struct (nested structs' too): their offsets from the struct's start, and types.</summary>
    internal static List<(int Off, TypeDesc Type)> ReferenceLeaves(TypeDesc st)
    {
        var r = new List<(int, TypeDesc)>();
        void Walk(TypeDesc t, int at)
        {
            // (an [InlineArray(N)] struct has one declared field and N elements of it at its size's stride)
            int repeat = t is MetadataType { IsInlineArray: true } ia ? ia.GetClassLayout().InlineArrayLength : 1;
            foreach (var f in t.GetFields())
            {
                if (f.IsStatic) continue;
                int stride = Kinds.SizeOf(f.FieldType);
                for (int i = 0; i < repeat; i++)
                {
                    if (Kinds.Of(f.FieldType) == VK.Ref) r.Add((at + IlContext.FieldOffset(f) + i * stride, f.FieldType));
                    else if (Kinds.Of(f.FieldType) == VK.Struct && Kinds.Counted(f.FieldType)) Walk(f.FieldType, at + IlContext.FieldOffset(f) + i * stride);
                }
            }
        }
        Walk(st, 0);
        return r;
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<TypeDesc, bool> _linksLeaves = new(); // (read by F2's wave threads)

    /// <summary>A struct some reference of which a copy of it can store into an Inside slot (the struct is in a class's
    /// Inside field, an array's Inside elements, wherever it is copied to): its stores go through arena.link at, leaf
    /// by leaf.</summary>
    internal bool LinksLeaves(TypeDesc st)
    {
        if (!Groups.Any || Kinds.Of(st) != VK.Struct || !Kinds.Counted(st)) return false;
        if (_linksLeaves.TryGetValue(st, out var r)) return r;
        r = ReferenceLeaves(st).Any(l => Groups.AddressStoreMayLink(l.Type));
        return _linksLeaves[st] = r;
    }
    /// <summary>(dst, src): a struct copied over another in place, each reference stored as a store through its
    /// address (counted, linked at its slot, the old one unlinked), then the bytes.</summary>
    internal LowFunction CopyAssignFn(TypeDesc st) => LinkedStructFn("rt.copy_assign_linked ", st, true);
    /// <summary>(dst): a struct's references let go as stores of null through their addresses, then its bytes zeroed.</summary>
    internal LowFunction ClearLinkedFn(TypeDesc st) => LinkedStructFn("rt.clear_linked ", st, false);

    /// <summary>Every reference a struct holds (and its nested structs') is of a kind no other thread can reach (thread escape, by the field's
    /// key), and the struct sits in no slot another thread can reach: a copy of it into a linked place needs no place lock nor store region,
    /// the unthreaded copy is right.</summary>
    bool LeavesLocal(TypeDesc st)
    {
        if (!ThreadBuild || Solution is not { } sol) return false;
        var esc = sol.ThreadEscape;
        if (esc.StructMayBeShared(st)) return false;
        bool ok = true;
        void Walk(TypeDesc t)
        {
            foreach (var f in t.GetFields())
            {
                if (f.IsStatic || !ok) continue;
                if (Kinds.Of(f.FieldType) == VK.Ref) { if (esc.MayShareField(f, f.FieldType)) ok = false; }
                else if (Kinds.Of(f.FieldType) == VK.Struct && Kinds.Counted(f.FieldType)) { if (esc.StructMayBeShared(f.FieldType)) ok = false; else Walk(f.FieldType); }
            }
        }
        Walk(st);
        return ok;
    }

    readonly Dictionary<(TypeDesc, bool), LowFunction> _linkedStructFns = new();
    LowFunction LinkedStructFn(string name, TypeDesc st, bool copy)
    {
        if (_linkedStructFns.TryGetValue((st, copy), out var f)) return f;
        if (InJob) return JobFn(_linkedStructFns, "linked struct", (st, copy), name + TypeName(st), copy ? new LowSig([VK.I32, VK.I32], []) : new LowSig([VK.I32], []), () => LinkedStructFn(name, st, copy));
        f = Module.AddFunction(name + TypeName(st), copy ? new LowSig([VK.I32, VK.I32], []) : new LowSig([VK.I32], []));
        _linkedStructFns[(st, copy)] = f;
        var e = new LowBuilder(f);
        // (threads: each reference in a store's region, Threads.cs)
        if (ThreadBuild && !LeavesLocal(st)) { EmitLinkedStructThreaded(e, st, copy); return f; }
        int v = e.AddLocal(VK.I32), old = e.AddLocal(VK.I32);
        int size = ((DefType)st).InstanceFieldSize.AsInt;
        foreach (var (off, _) in ReferenceLeaves(st))
        {
            void Slot() { e.Get(0); if (off != 0) { e.I32(off); e.Op(LOp.I32Add); } }
            if (copy) { e.Get(1); e.Load(LOp.I32Load, off); e.Call(ThreadBuild ? RetainPlain : Rt.Retain); } else e.I32(0);
            Slot(); e.Call(LinkAtFn); e.Set(v);
            e.Get(0); e.Load(LOp.I32Load, off); e.Set(old);
            e.Get(0); e.Get(v); e.Store(LOp.I32Store, off);
            e.Get(old); Slot(); e.Call(UnlinkAtFn);
        }
        // (the other bytes; the references are the same words by now)
        if (copy) { e.Get(0); e.Get(1); e.I32(size); e.Emit(LOp.MemoryCopy); }
        else { e.Get(0); e.I32(0); e.I32(size); e.Emit(LOp.MemoryFill); }
        return f;
    }

    /// <summary>(dst, src, count) -> 1: count structs moved over count others as copies (in the order that keeps
    /// overlapping ranges right), each by CopyAssignFn (Buffer.Memmove's Rt.MoveStructs; Array.Copy of an array of
    /// structs whose elements are Inside).</summary>
    internal LowFunction MoveStructsFn(TypeDesc st)
    {
        if (_moveStructs.TryGetValue(st, out var f)) return f;
        if (InJob) return JobFn(_moveStructs, "move structs", st, "rt.move_structs " + TypeName(st), new LowSig([VK.I32, VK.I32, VK.I32], [VK.I32]), () => MoveStructsFn(st));
        f = Module.AddFunction("rt.move_structs " + TypeName(st), new LowSig([VK.I32, VK.I32, VK.I32], [VK.I32]));
        _moveStructs[st] = f;
        var e = new LowBuilder(f);
        int size = ((DefType)st).InstanceFieldSize.AsInt, k = e.AddLocal(VK.I32);
        var copy = CopyAssignFn(st);
        void One() { e.Get(0); e.Get(k); e.I32(size); e.Op(LOp.I32Mul); e.Op(LOp.I32Add); e.Get(1); e.Get(k); e.I32(size); e.Op(LOp.I32Mul); e.Op(LOp.I32Add); e.Call(copy); }
        e.Get(0); e.Get(1); e.Op(LOp.I32LeU);
        e.If();
        { var ex = e.Block(); var tp = e.Loop(); e.Get(k); e.Get(2); e.Op(LOp.I32GeS); e.BrIf(ex); One(); e.Get(k); e.I32(1); e.Op(LOp.I32Add); e.Set(k); e.Br(tp); e.End(); e.End(); }
        e.Else();
        { e.Get(2); e.Set(k); var ex = e.Block(); var tp = e.Loop(); e.Get(k); e.I32(0); e.Op(LOp.I32LeS); e.BrIf(ex); e.Get(k); e.I32(1); e.Op(LOp.I32Sub); e.Set(k); One(); e.Br(tp); e.End(); e.End(); }
        e.End();
        e.I32(1);
        return f;
    }
    readonly Dictionary<TypeDesc, LowFunction> _moveStructs = new();

    /// <summary>(addr, count): count structs let go as ClearLinkedFn each.</summary>
    internal LowFunction ClearStructsFn(TypeDesc st)
    {
        if (_clearStructs.TryGetValue(st, out var f)) return f;
        if (InJob) return JobFn(_clearStructs, "clear structs", st, "rt.clear_structs " + TypeName(st), new LowSig([VK.I32, VK.I32], []), () => ClearStructsFn(st));
        f = Module.AddFunction("rt.clear_structs " + TypeName(st), new LowSig([VK.I32, VK.I32], []));
        _clearStructs[st] = f;
        var e = new LowBuilder(f);
        int size = ((DefType)st).InstanceFieldSize.AsInt, k = e.AddLocal(VK.I32);
        var ex = e.Block(); var tp = e.Loop();
        e.Get(k); e.Get(1); e.Op(LOp.I32GeS); e.BrIf(ex);
        e.Get(0); e.Get(k); e.I32(size); e.Op(LOp.I32Mul); e.Op(LOp.I32Add); e.Call(ClearLinkedFn(st));
        e.Get(k); e.I32(1); e.Op(LOp.I32Add); e.Set(k); e.Br(tp);
        e.End(); e.End();
        return f;
    }
    readonly Dictionary<TypeDesc, LowFunction> _clearStructs = new();

    static IEnumerable<FieldDesc> SimpleGroupsFields(TypeDesc x)
    {
        for (TypeDesc? c = x; c != null; c = c.BaseType)
            foreach (var f in c.GetFields())
                if (!f.IsStatic && Kinds.Counted(f.FieldType)) yield return f;
    }

    /// <summary>The size an object of x was allocated with (the object in local 0), as its destroy case frees it.</summary>
    void EmitObjectSize(LowBuilder e, TypeDesc x)
    {
        if (UniversalArena(3, e, x, Groups)) return;
        // (the universal array: arena.clear left its size in its word at 16, Lower/UniversalArrays.cs)
        if (IsUnivArray(x)) { e.Get(0); e.Load(LOp.I32Load, 16); return; }
        if (x is ArrayType at)
        {
            e.Get(0); e.Load(LOp.I32Load, 12); e.I32(Kinds.SizeOf(at.ElementType)); e.Op(LOp.I32Mul); EmitDataOffset(e, at); e.Op(LOp.I32Add);
        }
        else e.I32(x.IsValueType ? IlContext.ObjectHeader + Math.Max(4, Kinds.SizeOf(x)) : IlContext.InstanceSize((DefType)x));
    }

    /// <summary>arena.clear: a member's references released (its inside references were taken out of its slots
    /// first, Rt.ArenaVisit), and the weak handles left (its finalizer, if any, ran in the group's finalizer phase).</summary>
    void EmitArenaClear(LowBuilder e, TypeDesc x)
    {
        if (_marks) { e.Get(0); e.Call(FunctionFor(_onDestroy!)); e.Drop(); }
        // (the checked build: a reference to a member that dies with this one, its count zero already, is let go as
        // the shipped build's rt.release lets it go, with nothing done, not as a release too many)
        if (UniversalArena(0, e, x, Groups)) return;
        if (IsUnivArray(x)) { EmitUnivArrayArenaClear(e); return; }
        if (Checked) { EmitArenaClearChecked(e, x); return; }
        if (x.IsValueType)
        {
            if (Kinds.Counted(x)) { e.Get(0); e.I32(IlContext.ObjectHeader); e.Op(LOp.I32Add); e.Call(Rt.ReleaseStruct(x)); }
            return;
        }
        if (x is ArrayType at)
        {
            if (Kinds.Of(at.ElementType) == VK.Ref || Kinds.Counted(at.ElementType))
            {
                e.Get(0); EmitDataOffset(e, at); e.Op(LOp.I32Add); e.Get(0); e.Load(LOp.I32Load, 12); e.Call(Rt.Range(at.ElementType, false));
            }
            return;
        }
        for (TypeDesc? c = x; c != null; c = c.BaseType)
            foreach (var fd in c.GetFields())
            {
                if (fd.IsStatic) continue;
                if (Kinds.Of(fd.FieldType) == VK.Ref) ReleaseField(e, () => e.Get(0), fd);
                else if (Kinds.Of(fd.FieldType) == VK.Struct && Kinds.Counted(fd.FieldType)) { e.Get(0); e.I32(IlContext.FieldOffset(fd)); e.Op(LOp.I32Add); e.Call(Rt.ReleaseStruct(fd.FieldType)); }
            }
    }

    LowFunction? _releaseLive;
    /// <summary>(p): rt.release unless p is null or its count is zero (a member dying with the one being cleared).</summary>
    LowFunction ReleaseLiveFn
    {
        get
        {
            if (_releaseLive != null) return _releaseLive;
            if (InJob) return StandFn("rt.release_live", "rt.release_live", s_i_v, () => ReleaseLiveFn); // (at the join)
            _releaseLive = Module.AddFunction("rt.release_live", s_i_v);
            var e = new LowBuilder(_releaseLive);
            e.Get(0); e.If(); e.Get(0); e.Load(LOp.I32Load); e.If(); e.Get(0); e.Call(Rt.Release); e.End(); e.End();
            return _releaseLive;
        }
    }

    void EmitArenaClearChecked(LowBuilder e, TypeDesc x)
    {
        void Leaves(TypeDesc st, int at, int baseLocal)
        {
            foreach (var (off, _) in ReferenceLeaves(st)) { e.Get(baseLocal); e.Load(LOp.I32Load, at + off); e.Call(ReleaseLiveFn); }
        }
        if (x is ArrayType arr)
        {
            var et = arr.ElementType;
            if (!Kinds.Counted(et)) return;
            int es = Kinds.Of(et) == VK.Ref ? 4 : ((DefType)et).InstanceFieldSize.AsInt;
            int p = e.AddLocal(VK.I32), end = e.AddLocal(VK.I32);
            e.Get(0); EmitDataOffset(e, arr); e.Op(LOp.I32Add); e.Set(p);
            e.Get(p); e.Get(0); e.Load(LOp.I32Load, 12); e.I32(es); e.Op(LOp.I32Mul); e.Op(LOp.I32Add); e.Set(end);
            var exit = e.Block(); var top = e.Loop();
            e.Get(p); e.Get(end); e.Op(LOp.I32GeU); e.BrIf(exit);
            if (Kinds.Of(et) == VK.Ref) { e.Get(p); e.Load(LOp.I32Load); e.Call(ReleaseLiveFn); } else Leaves(et, 0, p);
            e.Get(p); e.I32(es); e.Op(LOp.I32Add); e.Set(p);
            e.Br(top);
            e.End(); e.End();
            return;
        }
        if (x.IsValueType) { Leaves(x, IlContext.ObjectHeader, 0); return; }
        for (TypeDesc? c = x; c != null; c = c.BaseType)
            foreach (var fd in c.GetFields())
            {
                if (fd.IsStatic) continue;
                if (Kinds.Of(fd.FieldType) == VK.Ref) { e.Get(0); e.Load(LOp.I32Load, IlContext.FieldOffset(fd)); e.Call(ReleaseLiveFn); }
                else if (Kinds.Of(fd.FieldType) == VK.Struct && Kinds.Counted(fd.FieldType)) Leaves(fd.FieldType, IlContext.FieldOffset(fd), 0);
            }
    }

    /// <summary>arena.finalize: a dying member's finalizer (Rt.FinPhase runs them all before any member is cleared):
    /// unless GC.SuppressFinalize skipped it or it ran before (the finalized bit), with its count raised meanwhile.</summary>
    void EmitArenaFinalize(LowBuilder e, MethodDesc fin)
    {
        const int finalizedBit = 0x20000000, raise = 0x40000000;
        if (_marks) { e.Get(0); e.Call(FunctionFor(_onFinalize!)); } else e.I32(1);
        e.If();
        e.Get(0); e.Load(LOp.I32Load, 8); e.I32(finalizedBit); e.Op(LOp.I32And); e.Op(LOp.I32Eqz);
        e.If();
        e.Get(0); e.Get(0); e.Load(LOp.I32Load, 8); e.I32(finalizedBit); e.Op(LOp.I32Or); e.Store(LOp.I32Store, 8);
        e.Get(0); e.Get(0); e.Load(LOp.I32Load); e.I32(raise); e.Op(LOp.I32Add); e.Store(LOp.I32Store);
        EmitFinalizerCall(e, fin);
        e.Get(0); e.Get(0); e.Load(LOp.I32Load); e.I32(raise); e.Op(LOp.I32Sub); e.Store(LOp.I32Store);
        e.End();
        e.End();
    }

    /// <summary>arena.visit: Rt.ArenaVisit on each Inside slot (Rt.ArenaVisitElement on each element of an array).</summary>
    void EmitArenaVisit(LowBuilder e, TypeDesc x, IGroupFacts g, Func<string, LowFunction>? rt = null)
    {
        LowFunction ArenaRt(string n) => rt != null ? rt(n) : this.ArenaRt(n);
        if (UniversalArena(1, e, x, g)) return;
        // (the universal array: each element's references by its descriptor, Lower/UniversalArrays.cs)
        if (IsUnivArray(x)) { EmitUnivArrayArenaVisit(e); EmitVisitDependents(e, x, g); return; }
        if (x is ArrayType at)
        {
            if (!g.IsInsideElements(x)) { EmitVisitDependents(e, x, g); return; }
            int i = e.AddLocal(VK.I32), end = e.AddLocal(VK.I32);
            e.Get(0); EmitDataOffset(e, at); e.Op(LOp.I32Add); e.Set(i);
            int es = Kinds.Of(at.ElementType) == VK.Ref ? 4 : ((DefType)at.ElementType).InstanceFieldSize.AsInt;
            var leaves = Kinds.Of(at.ElementType) == VK.Ref ? [0] : ReferenceLeaves(at.ElementType).Select(l => l.Off).ToList();
            e.Get(i); e.Get(0); e.Load(LOp.I32Load, 12); e.I32(es); e.Op(LOp.I32Mul); e.Op(LOp.I32Add); e.Set(end);
            var exit = e.Block(); var top = e.Loop();
            e.Get(i); e.Get(end); e.Op(LOp.I32GeU); e.BrIf(exit);
            foreach (var lo in leaves) { e.Get(i); if (lo != 0) { e.I32(lo); e.Op(LOp.I32Add); } e.Call(ArenaRt("ArenaVisitElement")); }
            e.Get(i); e.I32(es); e.Op(LOp.I32Add); e.Set(i);
            e.Br(top);
            e.End(); e.End();
            EmitVisitDependents(e, x, g);
            return;
        }
        foreach (var off in InsideOffsets(x, g)) { e.Get(0); e.I32(off); e.Op(LOp.I32Add); e.Call(ArenaRt("ArenaVisit")); }
        EmitVisitDependents(e, x, g);
    }

    /// <summary>A key's dependents' slots in its visit (5.5), when the program has dependent handles: for a marked
    /// object (the hash word's MarkedBit), WeakSlots.VisitDependents.</summary>
    void EmitVisitDependents(LowBuilder e, TypeDesc x, IGroupFacts g)
    {
        if (_visitDependents == null || !g.VisitsDependents(x)) return;
        const int markedBit = 0x40000000;
        e.Get(0); e.Load(LOp.I32Load, 8); e.I32(markedBit); e.Op(LOp.I32And);
        e.If(); e.Get(0); e.Call(_visitDependents); e.End();
    }
    LowFunction? _visitDependents;

    /// <summary>arena.is_slot (object, offset): 1 for an Inside slot of a class, 2 for an array's element, else 0.</summary>
    void EmitArenaIsSlot(LowBuilder e, TypeDesc x, IGroupFacts g)
    {
        if (UniversalArena(2, e, x, g)) return;
        if (IsUnivArray(x)) { EmitUnivArrayArenaIsSlot(e); return; }
        if (x is ArrayType at)
        {
            if (!g.IsInsideElements(x)) { e.I32(0); return; }
            e.Get(1); EmitDataOffset(e, at); e.Op(LOp.I32GeU);
            if (Kinds.Of(at.ElementType) != VK.Ref)
            {
                // (the offset within its element is one of the struct's references)
                int es = ((DefType)at.ElementType).InstanceFieldSize.AsInt, r = e.AddLocal(VK.I32);
                var leaves = ReferenceLeaves(at.ElementType);
                e.Get(1); EmitDataOffset(e, at); e.Op(LOp.I32Sub); e.I32(es); e.Op(LOp.I32RemU); e.Set(r);
                for (int k = 0; k < leaves.Count; k++) { e.Get(r); e.I32(leaves[k].Off); e.Op(LOp.I32Eq); if (k > 0) e.Op(LOp.I32Or); }
                if (leaves.Count == 0) e.I32(0);
                e.Op(LOp.I32And);
            }
            e.I32(1); e.Op(LOp.I32Shl);
            return;
        }
        var offs = InsideOffsets(x, g).ToList();
        if (offs.Count == 0) { e.I32(0); return; }
        for (int k = 0; k < offs.Count; k++) { e.Get(1); e.I32(offs[k]); e.Op(LOp.I32Eq); if (k > 0) e.Op(LOp.I32Or); }
    }

    /// <summary>rt.retain and rt.release with the member counts (RuntimeGen.EmitArenaSupport, without the fused drop):
    /// a member's count word is -(outside count + 2); -1 is immortal, 0 dead.</summary>
    void RewriteCounts()
    {
        var retainSlow = ArenaRt("ArenaRetain");
        var releaseSlow = ArenaRt("ArenaRelease");
        {
            var f = Rt.Retain; f.ResetBody();
            var e = new LowBuilder(f);
            int r = e.AddLocal(VK.I32);
            WatchEvent(e, 1);
            CheckedCount(e, false);
            e.Get(0); e.If();
            e.Get(0); e.Load(LOp.I32Load); e.Tee(r); e.I32(0); e.Op(LOp.I32GtS);
            e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(LOp.I32Add); e.Store(LOp.I32Store);
            e.Else();
            // (a member with outside references takes one more in its own word; its first goes to its arena's record)
            e.Get(r); e.I32(-2); e.Op(LOp.I32LtS);
            e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(LOp.I32Sub); e.Store(LOp.I32Store);
            e.Else(); e.Get(r); e.I32(-2); e.Op(LOp.I32Eq);
            e.If();
            if (Parts) IfPart(e, 0, () => { e.Get(0); e.Call(PartRetainSlowFn); }, () => { e.Get(0); e.Call(retainSlow); });
            else { e.Get(0); e.Call(retainSlow); }
            e.End();
            e.End();
            e.End();
            e.End();
            e.Get(0);
        }
        {
            var f = Rt.Release; f.ResetBody();
            var e = new LowBuilder(f);
            int r = e.AddLocal(VK.I32);
            WatchEvent(e, 2);
            CheckedCount(e, true);
            e.Get(0); e.If();
            e.Get(0); e.Load(LOp.I32Load); e.Tee(r); e.I32(1); e.Op(LOp.I32GtS);
            e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(LOp.I32Sub); e.Store(LOp.I32Store);
            e.Else();
            e.Get(r); e.I32(1); e.Op(LOp.I32Eq); e.If(); e.Get(0); e.I32(0); e.Store(LOp.I32Store); e.Get(0); e.Call(Rt.Destroy);
            e.Else();
            e.Get(r); e.I32(-3); e.Op(LOp.I32LtS);
            e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(LOp.I32Add); e.Store(LOp.I32Store);
            e.Else();
            // (its last outside reference, or a release too many, which the checked runtime reports)
            e.Get(r); e.I32(-1); e.Op(LOp.I32LtS);
            e.If();
            if (Parts) IfPart(e, 0, () => { e.Get(0); e.Call(PartReleaseSlowFn); }, () => { e.Get(0); e.Call(releaseSlow); });
            else { e.Get(0); e.Call(releaseSlow); }
            e.End();
            e.End();
            e.End();
            e.End();
            e.End();
        }
    }

    /// <summary>Rt.AllocObject's start: an object of a cycle-capable type is made with the arena prefix.</summary>
    void PrefixAlloc()
    {
        var m = CoreMethod("Il2Native.Runtime", "Rt", "AllocObject");
        var alloc = _countInner.TryGetValue(m, out var inner) ? inner : FunctionFor(m);
        // (AllocObject's own body is the plain allocation, a function of its own; AllocObject asks first, then calls it)
        var plain = Module.AddFunction(alloc.Name + " [plain]", alloc.Sig);
        plain.IsObjectAlloc = alloc.IsObjectAlloc;
        alloc.MoveBodyTo(plain);
        var pre = new LowBuilder(alloc);
        pre.Get(1); pre.Call(LateFn(ref _sccOfFn, "rt.scc_of", s_i_i));
        pre.If();
        pre.Get(0); pre.Get(1); pre.Call(ArenaRt("AllocObjectArena")); pre.Return();
        pre.End();
        for (int i = 0; i < alloc.Sig.Params.Length; i++) pre.Get(i);
        pre.Call(plain);
        pre.Finish();
        // (where the allocating code names the type, which of the two it is is known here: its call goes straight to
        // the one, AllocObjectArena or the plain allocation without the question, as the operation-tree front end did.
        // Not in a counting build, whose counters are AllocObject's own)
        if (CountObjects || RcStats != null) return;
        _plainAlloc = plain;
        var arena = ArenaRt("AllocObjectArena");
        var g = Groups;
        // (the calls found in each body on every core, read only; then rewritten here, in the functions' order)
        var fns = Module.Functions;
        int typeCount = _types.Count;
        var found = new List<Node>?[fns.Count];
        Work.Each(fns.Count, i =>
        {
            var f = fns[i];
            if (f.IsImport || f == alloc || f == plain || f.Body == null) return;
            List<Node>? l = null;
            foreach (var n in f.Body.Nodes())
                if (n.Op == Opc.Call && ReferenceEquals(n.X, alloc) && n.A.Length >= 2 && n.A[1].Op == Opc.Const && n.A[1].X is TypeIdRef t && t.Id < typeCount)
                    (l ??= []).Add(n);
            found[i] = l;
        });
        foreach (var l in found)
            if (l != null) foreach (var n in l) n.X = g.SccOf(_types[((TypeIdRef)n.A[1].X!).Id]) != 0 ? arena : plain;
    }

    readonly Dictionary<MethodDesc, LowFunction> _countInner = new();
}
