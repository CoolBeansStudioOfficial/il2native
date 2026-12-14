#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Il2Native.IL.Types;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

// How lowering reads the method's plan (the contract between the planner and lowering). Every table left unset reads as the naive lowering, so MethodPlan.Naive lowers byte for byte as before:
// - Own[v] Guaranteed or Trivial: v's local holds no count. Its load (and a cast, a catch value, a phi copy into it)
//   takes none, and the unwind cleanup does not release it. Counts[load] Elided also means the load takes none.
// - Counts[Retain/Release] Elided: nothing. Atomic (and Loads' LoadRetain): plain, and only in a program the solution
//   says is single-threaded (the atomic forms are for threaded programs); in a threaded one it is an internal error.
// - Loads[load] Take: an Owned load that takes no count, the slot's moves
//   into it; Stores[st] InitAfterTake, the take's overwrite: lowered like Init.
// - an Owned value whose count is held at no operation that can throw (FindUnwindFree): no unwind release, no zeroing.
// - Stores[st] Init, or Counts[st] Elided: the old value is neither read nor released. Every other store kind is Plain
//   (the group kinds are the group machinery's).
// - Args[call][i], aligned with call.A (a constructor's new object is always lent): Lend as before; HandOver (or a
//   Moves bit on a call operand) moves the caller's count in (its local is cleared at the call; a struct copy is
//   moved, not counted, and not released after the call); KeepAlive is one retain at the push, which the callee keeps.
// - Callees[call]: the entry called. A variant only at a direct call or a constructor (IlCompiler.VariantFor).
// - Entry BorrowReturn: a return takes no count.
// - Allocs[NewObj/Box/NewArr] Virtual or FrameOwned: a frame slot made with Rt.InitFrameObject (an immortal count).
//   The plan's Release of the value releases its children and empties the slot (so does making the slot again, and
//   an exception leaving the function, for what it still holds). Virtual is lowered as a frame slot for now.
// - Categories: Lower/RcStats.cs's counter at every count operation, the implied ones included.
sealed partial class FunctionLowering
{
    /// <summary>The frame objects: their slot offset, size and the type whose children they hold.</summary>
    readonly Dictionary<FNode, (int Off, int Size, TypeDesc Type)> _frameObj = new();
    readonly List<FNode> _frameObjOrder = [];

    /// <summary>The value holds a count of its own (Owned: the default).</summary>
    bool Holds(FNode v) => _own.Own.IsEmpty || _own.Own[v].Kind == OwnKind.Owned;

    /// <summary>The plan's borrow path for a value that holds no count (null: it holds one, or the plan has none).</summary>
    internal BorrowPath? BorrowPathOf(FNode v) => Holds(v) ? null : _own.Own[v].Path;

    /// <summary>A load (or a cast, a catch value) of a counted value takes a count.</summary>
    internal bool LoadRetains(FNode n)
    {
        if (_own.Own.IsEmpty && _own.Counts.IsEmpty && _own.Loads.IsEmpty) return true;
        if (!Holds(n)) return false;
        // (a take: the slot's count moves into the value, the slot is overwritten before anything reads it, 2.4)
        if (_own.Loads[n] == LoadKind.Take) return false;
        if (_own.Loads[n] == LoadKind.LoadRetain) SingleThreadOnly(n, "rt.load_retain");
        return Kind(n) != CountKind.Elided;
    }

    /// <summary>A store reads and releases the old value.</summary>
    bool OldReleased(FNode store) => (_own.Stores.IsEmpty || _own.Stores[store] is not (StoreKind.Init or StoreKind.InitAfterTake)) && Kind(store) != CountKind.Elided;

    /// <summary>A site's count kind; an atomic one is lowered plain only in a single-threaded program.</summary>
    CountKind Kind(FNode site)
    {
        if (_own.Counts.IsEmpty) return CountKind.Plain;
        var k = _own.Counts[site];
        if (k == CountKind.Atomic) SingleThreadOnly(site, "an atomic count");
        return k;
    }

    void SingleThreadOnly(FNode site, string what)
    {
        if (C.Solution == null || C.Solution.Threaded)
            throw new PlanVerifyException($"{_body.Method}: {what} at {site.Op} #{site.Id} in a program that can start threads (S3)");
    }

    ArgConv Conv(FNode call, int i) => _own.Args.IsEmpty || _own.Args[call] is not { } a || i >= a.Length ? ArgConv.Lend : a[i];

    /// <summary>The caller's count of operand i moves into the call.</summary>
    bool ArgMoves(FNode call, int i) => (call.Moves & (1u << i)) != 0 || Conv(call, i) == ArgConv.HandOver;

    /// <summary>An executed-count site (IL2NATIVE_COUNT_RC=1): the plan's category, else the site's own.</summary>
    void Rc(FNode site, RcCategory fallback)
    {
        if (C.RcStats is not { } s) return;
        var c = _own.Categories[site];
        s.Count(E, _body.Method, site, c != RcCategory.None ? c : fallback);
    }

    /// <summary>The category of a load's count when it is a flip (4.6) of a borrow from that root.</summary>
    static RcCategory LoadCategory(FNode n) => n.Op switch
    {
        Opc.LdFld => RcCategory.FlipField, Opc.LdElem => RcCategory.FlipElem, Opc.LdSFld => RcCategory.FlipStatic,
        Opc.VarLd => RcCategory.FlipVar, _ => RcCategory.Generic,
    };

    /// <summary>The function a direct call or a constructor calls: the entry the plan chose (4.4).</summary>
    LowFunction Direct(FNode n, MethodDesc m)
    {
        if (_own.Callees.IsEmpty) return C.FunctionFor(m);
        var v = _own.Callees[n];
        return v.Kind == VariantKind.Entry ? C.FunctionFor(m) : C.VariantFor(m, v);
    }

    /// <summary>A call that cannot take a variant (dispatch, a delegate's invoke, an intrinsic) must be planned for the
    /// method's own entry.</summary>
    void EntryOnly(FNode n)
    {
        if (!_own.Callees.IsEmpty && _own.Callees[n].Kind != VariantKind.Entry)
            throw new PlanVerifyException($"{_body.Method}: {n.Op} #{n.Id} names the variant {_own.Callees[n].Suffix}, which only a direct call can use");
    }

    /// <summary>A call the compiler expands (IlCompiler.TryIntrinsic), with the plan's argument conventions: what the
    /// intrinsic keeps (KeepAlive) is counted once more after it, what is handed over is no longer the caller's.</summary>
    bool TryIntrinsicCall(MethodDesc m, FNode n)
    {
        if (!C.TryIntrinsic(E, m, n, this)) return false;
        EntryOnly(n);
        if (n.Moves == 0 && (_own.Args.IsEmpty || _own.Args[n] == null)) return true;
        for (int i = 0; i < n.A.Count; i++)
        {
            var a = n.A[i];
            if (a.Kind != VK.Ref) { if (a.Kind == VK.Struct && Conv(n, i) != ArgConv.Lend) throw new PlanVerifyException($"{_body.Method}: a struct argument of the intrinsic {m} is not lent"); continue; }
            if (ArgMoves(n, i)) Clear(a);
            else if (Conv(n, i) == ArgConv.KeepAlive && !CountElided(a)) { Rc(n, RcCategory.OwnedConvention); Get(a); E.Call(RetainFn(a)); E.Drop(); }
        }
        return true;
    }

    /// <summary>IL2NATIVE_LOWER_STATS=1: at exit, on stderr, the frame object sites and the variant functions lowered,
    /// and the variants' WASM body sizes (instructions).</summary>
    internal static readonly bool Stats = Environment.GetEnvironmentVariable("IL2NATIVE_LOWER_STATS") == "1";
    static int s_frameSites, s_frameBytes, s_functions, s_instructions;
    static readonly Dictionary<VariantKind, (int Count, int Instructions)> s_variants = new();
    static bool s_statsHooked;
    static IlCompiler? s_statsOf;

    void CountStats()
    {
        lock (s_variants)
        {
            if (!s_statsHooked)
            {
                s_statsHooked = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) =>
                {
                    Console.Error.WriteLine($"lower: {s_functions} functions ({s_instructions} instructions), {s_frameSites} frame object sites ({s_frameBytes} bytes of frame)");
                    foreach (var (k, (c, ins)) in s_variants.OrderBy(p => p.Key)) Console.Error.WriteLine($"lower: {c} {k} variants ({ins} instructions)");
                };
            }
            // (each round lowers the program again: the last round's are the ones reported)
            if (s_statsOf != C) { s_statsOf = C; s_functions = s_instructions = s_frameSites = s_frameBytes = 0; s_variants.Clear(); }
            s_functions++; s_instructions += _fn.Body?.ValueCount ?? 0;
            s_frameSites += _frameObj.Count;
            foreach (var (_, (_, size, _)) in _frameObj) s_frameBytes += size;
            if (_own.Entry.Kind != VariantKind.Entry)
            {
                var (c, ins) = s_variants.GetValueOrDefault(_own.Entry.Kind);
                s_variants[_own.Entry.Kind] = (c + 1, ins + (_fn.Body?.ValueCount ?? 0));
            }
        }
    }

    // ------------------------------------------------------------------ unwinding only what a throw can find held

    /// <summary>The Owned reference values that hold no count at any operation that can throw: an exception never finds
    /// them holding one, so neither the function's cleanup nor a handler's entry releases them, and their local need
    /// not be zeroed when the count goes (only those two read a local whose value is gone). Empty in the naive plan.</summary>
    HashSet<FNode> _unwindFree = [];

    /// <summary>A forward may-analysis over the planned body: a value holds its count from its definition (an Owned
    /// phi from its block's entry) until a Release of it, an operation its count moves into (a Moves bit, a call's
    /// HandOver: a call's moved operands are cleared before the call runs, so the call does not find them held), or a
    /// phi copy that moves it. Every value held at an operation that can throw (MayThrow), its operands included, is
    /// unwound; a handler's entry starts from everything its try's blocks may hold; a finally's end flows to its
    /// leave targets. A dead end (a call that never returns) still holds what it holds: the walk never forgets a
    /// count that no operation consumed.</summary>
    /// <summary>A call the compiler may expand in place (IlCompiler.TryIntrinsic: an Il2Native.Runtime intrinsic, an
    /// upstream one, RuntimeType's activation): a superset, read before anything is emitted.</summary>
    static bool ExpandsInline(FNode n)
    {
        if (n.Op != Opc.Call || n.X is not MethodDesc m) return false;
        if (m.GetTypicalMethodDefinition() is EcmaMethod em && em.HasCustomAttribute("Il2Native.Runtime", "IntrinsicAttribute")) return true;
        if (IlCompiler.IsUpstreamIntrinsic(m)) return true;
        return m.OwningType is MetadataType t && t.GetName() == "RuntimeType" && t.GetNamespace() == "System";
    }

    partial void FindUnwindFree()
    {
        if (_own.Own.IsEmpty) return;
        var cand = new HashSet<FNode>();
        foreach (var v in _own.CountedValues)
            if (v.Kind == VK.Ref && Holds(v) && !_frameObj.ContainsKey(v) && v.Op is not (Opc.Const or Opc.LdNull or Opc.LdStr)) cand.Add(v);
        if (cand.Count == 0) return;
        var thrown = new HashSet<FNode>();
        // (a block's set made when something first flows into it: one nothing reaches is read as empty)
        var heldIn = new Dictionary<FBlock, HashSet<FNode>?>(_body.Blocks.Count);
        foreach (var b in _body.Blocks) heldIn[b] = null;
        var ends = Ownership.FinallyEnds(_body);
        var exc = new Dictionary<FBlock, List<FBlock>>(_body.Blocks.Count);
        foreach (var b in _body.Blocks) exc[b] = Ownership.ExceptionSuccs(b);
        bool Into(FBlock t, HashSet<FNode> from)
        {
            if (from.Count == 0) return false;
            var into = heldIn[t];
            if (into == null) heldIn[t] = into = new HashSet<FNode>();
            return Union(into, from);
        }
        // (a block's working sets, refilled per block: only their members are read, and what flows on is copied into the
        // successors' sets)
        var hcur = new HashSet<FNode>(); var hever = new HashSet<FNode>(); var hedge = new HashSet<FNode>();
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var b in _body.Blocks)
            {
                hcur.Clear(); if (heldIn[b] is { } hin) hcur.AddAll(hin);
                foreach (var phi in b.Phis) if (cand.Contains(phi)) hcur.Add(phi);
                hever.Clear(); hever.AddAll(hcur);
                foreach (var n in b.Code)
                {
                    bool call = n.Op is Opc.Call or Opc.NewObj or Opc.CallI;
                    // (a call clears what it is handed before it is made, so a throw out of the callee is the callee's;
                    // an intrinsic's expansion clears it after, so a throw inside it, Interlocked.Exchange on a null
                    // location, still finds the operand the caller's)
                    bool after = call && ExpandsInline(n);
                    if (after && MayThrow(n)) foreach (var v in hcur) thrown.Add(v);
                    if (call) for (int i = 0; i < n.A.Count; i++) if (ArgMoves(n, i)) hcur.Remove(n.A[i]);
                    if (!after && MayThrow(n)) foreach (var v in hcur) thrown.Add(v);
                    // (a newobj's object is the caller's while its constructor runs: a constructor that throws leaves it
                    // to the caller's unwinding)
                    if (n.Op == Opc.NewObj && cand.Contains(n) && MayThrow(n)) thrown.Add(n);
                    if (n.Op == Opc.Release && n.A.Count > 0) hcur.Remove(n.A[0]);
                    for (int i = 0; i < n.A.Count && i < 32; i++) if ((n.Moves & (1u << i)) != 0) hcur.Remove(n.A[i]);
                    if (cand.Contains(n)) { hcur.Add(n); hever.Add(n); }
                }
                foreach (var h in exc[b]) changed |= Into(h, hever);
                if (ends.TryGetValue(b, out var bends)) foreach (var t in bends) changed |= Into(t, hcur);
                var succs = b.Succs;
                for (int si = 0; si < succs.Count; si++)
                {
                    var s = succs[si];
                    // (each successor once, in its first place: Distinct's order)
                    if (succs.IndexOf(s) != si) continue;
                    int pi = s.Preds.IndexOf(b);
                    var o = hcur;
                    if (pi >= 0 && s.Phis.Count > 0)
                    {
                        o = hedge; o.Clear(); o.AddAll(hcur);
                        foreach (var phi in s.Phis) if (_own.PhiMoves.Contains((phi, pi))) o.Remove(phi.A[pi]);
                    }
                    changed |= Into(s, o);
                }
            }
        }
        cand.ExceptWith(thrown);
        // (a release at a join where only some predecessors held the value, the plan's releases at a block's entry,
        // reads a local zeroed on the paths that let the count go: such a value keeps its zeroing and its cleanup. The
        // others are released only where they surely hold their count: a must-analysis, top until a path reaches)
        if (cand.Count > 0)
        {
            var mustIn = new Dictionary<FBlock, HashSet<FNode>?>();
            foreach (var b in _body.Blocks) mustIn[b] = b.Preds.Count == 0 ? [] : null;
            var notSure = new HashSet<FNode>();
            // (a block's working sets, refilled per block: what flows on is copied into or met with the successors' sets)
            var cur = new HashSet<FNode>(); var edgeSet = new HashSet<FNode>();
            for (bool changed = true; changed;)
            {
                changed = false;
                foreach (var b in _body.Blocks)
                {
                    if (mustIn[b] is not { } start) continue;
                    cur.Clear(); cur.AddAll(start);
                    foreach (var phi in b.Phis) if (cand.Contains(phi)) cur.Add(phi);
                    foreach (var n in b.Code)
                    {
                        if (n.Op == Opc.Release && n.A.Count > 0)
                        {
                            if (cand.Contains(n.A[0]) && !cur.Contains(n.A[0]) && _own.Categories[n] != RcCategory.Unwind) notSure.Add(n.A[0]);
                            cur.Remove(n.A[0]);
                        }
                        bool call = n.Op is Opc.Call or Opc.NewObj or Opc.CallI;
                        for (int i = 0; i < n.A.Count; i++) if ((i < 32 && (n.Moves & (1u << i)) != 0) || call && ArgMoves(n, i)) cur.Remove(n.A[i]);
                        if (cand.Contains(n)) cur.Add(n);
                    }
                    // (the finally's leave targets, then each successor once in its first place: the order of ends.Concat(Succs.Distinct()))
                    if (ends.TryGetValue(b, out var bends)) foreach (var t in bends) Flow(b, t);
                    var succs = b.Succs;
                    for (int si = 0; si < succs.Count; si++) if (succs.IndexOf(succs[si]) == si) Flow(b, succs[si]);
                    void Flow(FBlock b, FBlock t)
                    {
                        var o = cur;
                        int pi = t.Preds.IndexOf(b);
                        if (pi >= 0 && t.Phis.Count > 0 && b.Succs.Contains(t))
                        {
                            o = edgeSet; o.Clear(); o.AddAll(cur);
                            foreach (var phi in t.Phis) if (_own.PhiMoves.Contains((phi, pi))) o.Remove(phi.A[pi]);
                        }
                        if (mustIn[t] is not { } old) { mustIn[t] = new HashSet<FNode>(o); changed = true; }
                        else { int c = old.Count; old.IntersectWith(o); changed |= old.Count != c; }
                    }
                }
            }
            cand.ExceptWith(notSure);
        }
        _unwindFree = cand;
    }

    partial void UnwindFree(FNode v, ref bool free) { if (_unwindFree.Contains(v)) free = true; }

    static bool Union(HashSet<FNode> into, HashSet<FNode> from)
    {
        int c = into.Count;
        into.UnionWith(from);
        return into.Count != c;
    }

    /// <summary>The operation may raise an exception (a call, a check that throws, a store or a release that can run
    /// a finalizer, a throw). What cannot: constants, arithmetic without a check, comparisons, phis, a variable's or a
    /// parameter's read, an address of a variable, a retain, branches, a return; a trap is not an exception.</summary>
    static bool MayThrow(FNode n) => n.Op switch
    {
        Opc.Const or Opc.Arg or Opc.Phi or Opc.Select or Opc.Cmp or Opc.Un or Opc.LdNull or Opc.LdStr or Opc.LdToken or Opc.VarLd
            or Opc.LocA or Opc.SizeOf or Opc.Retain or Opc.CatchVal or Opc.LdFtn or Opc.Br or Opc.BrIf or Opc.Switch or Opc.Leave
            or Opc.Ret or Opc.Unreachable => false,
        Opc.Bin => n.Ovf || (BinOp)n.Sub is BinOp.Div or BinOp.DivUn or BinOp.Rem or BinOp.RemUn && n.Kind is VK.I32 or VK.I64,
        Opc.Conv => n.Ovf,
        Opc.VarSt => n.A.Count > 0 && Ownership.IsRef(n.A[0]),
        _ => true,
    };

    // ------------------------------------------------------------------ frame objects (2.3)

    const int MaxFrameObjectSize = 256;

    void ReserveFrameObject(FNode n)
    {
        TypeDesc type;
        int size;
        switch (n.Op)
        {
            case Opc.NewObj when ((MethodDesc)n.X!).OwningType is DefType { IsValueType: false, IsString: false, IsDelegate: false } t:
                type = t; size = IlContext.InstanceSize(t); break;
            case Opc.Box when !Kinds.BoxMayBeNull((TypeDesc)n.X!): // (a universal box: its size is known at run time only, and it may be null)
                type = (TypeDesc)n.X!; size = IlContext.ObjectHeader + System.Math.Max(4, Kinds.SizeOf(type)); break;
            case Opc.NewArr when n.A[0].Op == Opc.Const && n.A[0].I >= 0 && n.Type is ArrayType at:
                type = at; size = IlCompiler.ArrayDataOffset(at) + (int)n.A[0].I * Kinds.SizeOf(at.ElementType); break;
            default:
                throw new PlanVerifyException($"{_body.Method}: {n.Op} #{n.Id} is planned {_own.Allocs[n]}, which lowering makes only for an object, a box or an array of a constant length");
        }
        if (size > MaxFrameObjectSize) throw new PlanVerifyException($"{_body.Method}: {n.Op} #{n.Id} ({type}, {size} bytes) is above the frame object cap of {MaxFrameObjectSize}");
        if (IlCompiler.FinalizerOf(type) != null) throw new PlanVerifyException($"{_body.Method}: {n.Op} #{n.Id} ({type}) is finalizable: a frame object's finalizer is not lowered yet");
        size = (size + 7) & ~7;
        _frameSize = (_frameSize + 7) & ~7;
        _frameObj[n] = (_frameSize, size, type);
        _frameSlots.Add((_frameSize, size));
        _frameObjOrder.Add(n);
        _frameSize += size;
    }

    /// <summary>A frame object made: what its slot still holds released, then the object's header (immortal).</summary>
    void AllocFrame(FNode n)
    {
        var (off, size, type) = _frameObj[n];
        C.Constructed(type);
        FrameDrop(n);
        FrameAddr(off); E.I32(size); E.Tid(C.TypeId(type));
        E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "Rt", "InitFrameObject")));
        Set(n);
        if (type is ArrayType) { E.Get(L(n)); E.I32((int)n.A[0].I); E.Store(LOp.I32Store, 12); }
    }

    /// <summary>A frame object's children released and its slot emptied (zero: its count reads as none, so a retain or
    /// a release of a stale address does nothing).</summary>
    void FrameDrop(FNode n)
    {
        var (off, size, type) = _frameObj[n];
        if (type is ArrayType at)
        {
            if (Kinds.Counted(at.ElementType))
            {
                FrameAddr(off + IlCompiler.ArrayDataOffset(at)); FrameAddr(off); E.Load(LOp.I32Load, 12);
                E.Call(C.Rt.Range(at.ElementType, false));
            }
        }
        else if (type.IsValueType) { if (Kinds.Counted(type)) { FrameAddr(off + IlContext.ObjectHeader); E.Call(C.Rt.ReleaseStruct(type)); } }
        else
            for (TypeDesc? c = type; c != null; c = c.BaseType)
                foreach (var fd in c.GetFields())
                {
                    if (fd.IsStatic) continue;
                    if (Kinds.Of(fd.FieldType) == VK.Ref) C.ReleaseField(E, () => FrameAddr(off), fd);
                    else if (Kinds.Of(fd.FieldType) == VK.Struct && Kinds.Counted(fd.FieldType)) { FrameAddr(off + IlContext.FieldOffset(fd)); E.Call(C.Rt.ReleaseStruct(fd.FieldType)); }
                }
        FrameAddr(off); E.I32(0); E.I32(size); E.Emit(LOp.MemoryFill);
    }
}
