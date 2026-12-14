#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

// Ownership, uniqueness and provenance inference.
//
// One whole-program solve over the bodies the reach phase holds, in the solve phase after the type sets and groups. It
// reads the marked set and the final facts only (the type sets' boundary, the summaries, the call graph) and adds no
// helper of its own. Every fact is a may-set that only grows: Prov per value, ParamProv,
// ResultProv, the stored-parameter masks and Shared(k); the must-facts (Unique, detached) are the emptiness of their
// counter-evidence, read off the final solution. Paths (Path, ResultPath) are functions of the values' paths, with a
// phi of two different paths falling to a path of its own (Val), so they settle too.
//
// The soundness boundary of Unique is Groups': every store of a reference into the heap is seen
// (field, element, static and address stores, the reference-slot APIs, the counted block copies), a raw reference store
// through a pointer makes every key Shared, reflection's FieldInfo.SetValue every field key, and every key written by a
// late import of an earlier round (a seed), or by a covered method whose body is not held, is Shared.
//
// Nothing reads it yet (piece 1 lands with no consumer: modules are byte-identical). Switches: IL2NATIVE_OWNERS_DUMP=file
// (every key with the first site that made it Shared, every method summary, sorted),
// IL2NATIVE_OWNERS_TRACE=1 (sizes, time and memory of the solve). With DUMP or TRACE the solve runs in the solve phase
// (Solver.Solve), otherwise when a consumer first asks.

/// <summary>A may-set of the places an object may be held by a heap slot: <c>Key(k)</c> atoms, <c>Arg(i)</c> atoms
/// (bit i: whatever the caller passed for parameter i) and Unknown. Empty: detached (fresh, or taken out of its slot).</summary>
public readonly record struct Prov(IdSet Keys, uint Args, bool Unknown)
{
    public static readonly Prov Detached = new(IdSet.Empty, 0, false);
    public static readonly Prov Top = new(IdSet.Empty, 0, true);
    public bool IsDetached => Keys.IsEmpty && Args == 0 && !Unknown;
    public Prov Join(Prov o, SetPool pool) => new(pool.Join(Keys, o.Keys), Args | o.Args, Unknown | o.Unknown);
    public override string ToString() => IsDetached ? "detached" : (Unknown ? "?" : "") + (Keys.IsEmpty ? "" : Keys.ToString()) + (Args == 0 ? "" : $" args:{Args:x}");
}

/// <summary>An access path's root. Any: an unknown prefix (a path longer than <see cref="AccessPath.MaxSteps"/>, or a
/// callee's root the caller cannot name).</summary>
public enum PathRoot : byte { Arg, Val, Static, Var, Any }

/// <summary>An access path: a root and its last <see cref="MaxSteps"/> steps. Immutable; compared by value. A static
/// root names the static's own slot: <c>Static(s)</c> is the object in static s, <c>Static(s).f</c> its field f. A write of
/// static s is the slot <c>(Static(s), s)</c>: a container of root Static with no steps whose key is that static.</summary>
public sealed class AccessPath : IEquatable<AccessPath>
{
    public const int MaxSteps = 6;
    public readonly PathRoot Root;
    /// <summary>Arg: the parameter index; Val: the node's id; Static: the static's key id; Var: the slot; Any: 0.</summary>
    public readonly int Index;
    public readonly PathStep[] Steps;

    public AccessPath(PathRoot root, int index, PathStep[] steps)
    {
        if (steps.Length > MaxSteps) { steps = steps[^MaxSteps..]; root = PathRoot.Any; index = 0; }
        Root = root; Index = root == PathRoot.Any ? 0 : index; Steps = steps;
        var h = new HashCode(); h.Add(Root); h.Add(Index);
        foreach (var s in Steps) h.Add(s);
        _hash = h.ToHashCode();
    }

    // (made with the path: a path is hashed and compared in every write set of every flow)
    readonly int _hash;

    public static readonly AccessPath AnyRoot = new(PathRoot.Any, 0, []);

    public AccessPath Append(PathStep s) => new(Root, Index, [.. Steps, s]);

    /// <summary>A callee's path in the caller's terms: an Arg(i) root replaced by the caller's path for argument i (null:
    /// the caller cannot name it, root Any).</summary>
    public AccessPath Substitute(Func<int, AccessPath?> argPath)
    {
        if (Root != PathRoot.Arg) return Root is PathRoot.Val or PathRoot.Var ? AnyWith(Steps) : this;
        var p = argPath(Index);
        return p == null ? AnyWith(Steps) : Steps.Length == 0 ? p : new(p.Root, p.Index, [.. p.Steps, .. Steps]);
    }

    /// <summary>The path in a summary's roots (Arg, Static, Any): a body's own Val and Var roots become Any.</summary>
    public AccessPath InSummaryRoots() => Root is PathRoot.Val or PathRoot.Var ? AnyWith(Steps) : this;

    static AccessPath AnyWith(PathStep[] steps) => steps.Length == 0 ? AnyRoot : new(PathRoot.Any, 0, steps);

    public bool Equals(AccessPath? o) => o != null && (ReferenceEquals(this, o) || _hash == o._hash && Root == o.Root && Index == o.Index && Steps.AsSpan().SequenceEqual(o.Steps));
    public override bool Equals(object? o) => Equals(o as AccessPath);
    public override int GetHashCode() => _hash;
    public override string ToString() => (Root == PathRoot.Any ? "*" : Root + "(" + Index + ")") + string.Concat(Steps.Select(s => (s.Elem ? "[" : ".") + s.Key + (s.Elem ? "]" : "")));
}

/// <summary>A slot: a container as an access path and a key id (-1: every key, a wild write).</summary>
public readonly record struct SlotRef(AccessPath Container, int Key)
{
    public bool Wild => Key < 0;
}

/// <summary>What a key's slots are: counted owning references, a part's back reference, or frozen (init-only or
/// persistent).</summary>
public enum KeyEdge : byte { Owning, Back, Frozen }

/// <summary>Why a write may break a borrowed path (Borrows' statistics).</summary>
public enum ConflictReason : byte { None, TypeAndPath, SharedStep, RootAlias, Wild, Finalizer, Thread, Top }

/// <summary>A method's ownership summary, closed over its callees. Arg(i) atoms and roots stay symbolic: a caller
/// substitutes its own arguments.</summary>
public sealed class MethodOwners
{
    public static readonly MethodOwners Top = new() { ResultProv = Prov.Top, Writes = [new SlotRef(AccessPath.AnyRoot, -1)], StoredParams = ~0u, StoresUnknown = ~0u };
    public Prov[] ParamProv = [];
    public Prov ResultProv = Prov.Top;
    public AccessPath? ResultPath;
    /// <summary>The result is fresh and its reachable slots hold only fresh or frozen values (Groups' isolated value;
    /// IsFreshResult).</summary>
    public bool ResultIsolated;
    /// <summary>Sorted, at most 64 entries; past the cap one wild-container entry per key (today's Mods). Its projection on
    /// keys holds the method's Mods (a write the paths do not place is an entry with root Any).</summary>
    public IReadOnlyList<SlotRef> Writes
    {
        get { if (_finish != null) lock (this) if (_finish is { } f) { _writes = f(_writes); _finish = null; WildKeys = null; } return _writes; }
        set => _writes = value;
    }
    /// <summary>The solve's Writes when past the cap (every entry a wild container): their keys, sorted (BodyFlow.CalleeWrites
    /// joins them whole). Null once FinishWrites ran, or below the cap.</summary>
    internal int[]? WildKeys;
    IReadOnlyList<SlotRef> _writes = [];
    // (the solve's last step, made when Writes is first read: the method's Mods folded in, OwnerFacts.FinishWrites)
    internal Func<IReadOnlyList<SlotRef>, IReadOnlyList<SlotRef>>? _finish;
    /// <summary>The slots the method leaves cleared after reading them, the value read returned (2.4: Stack.Pop).</summary>
    public IReadOnlyList<SlotRef> Takes = [];
    /// <summary>Bit i: the call may store what is passed for parameter i into a heap slot (here or in a callee), so the
    /// caller counts the call as a store of its argument (2.3 rule 2).</summary>
    public uint StoredParams;
    /// <summary>Bit i: a store of parameter i that the summary cannot name a key for (an unknown callee).</summary>
    public uint StoresUnknown;
    /// <summary>Per parameter, the keys a store of it (here or in a callee) writes.</summary>
    public IdSet[] ParamKeys = [];
}

/// <summary>The program's ownership facts, solved once in the solve phase.</summary>
public sealed partial class OwnerFacts
{
    // (equal wild-key unions as one array: BodyFlow.Summarize)
    internal readonly Dictionary<int[], int[]> Unions = new(new BodyFlow.KeysComparer());

    /// <summary>Equal key lists as one array (Unions). Its value is the list itself, equal by content whichever array is kept, so the
    /// table changes no answer: outside the jobs shared under its lock (the solve's stage 1 runs on the pool), in a lowering job the
    /// shared table read and the job's own lists kept in its layer (JobLayer: they may name the job's own keys), with no lock.</summary>
    internal int[] Union(int[] keys)
    {
        if (JobLayer.InJob) return Unions.TryGet(keys, out var mine) ? mine : Unions.Put(keys, keys);
        lock (Unions) return Unions.TryGetValue(keys, out var same) ? same : Unions[keys] = keys;
    }
    // (the solve's unions of two wild-key arrays, by the arrays (each interned, Union): a summary's callees' arrays are mostly the same
    // ones run after run of a component, and their union was most of the solve (f449: 0.75 s of 2 s, the same unions made again))
    readonly Dictionary<(int[], int[]), int[]> _wildJoins = new(new PairRefComparer());

    sealed class PairRefComparer : IEqualityComparer<(int[] A, int[] B)>
    {
        public bool Equals((int[] A, int[] B) x, (int[] A, int[] B) y) => ReferenceEquals(x.A, y.A) && ReferenceEquals(x.B, y.B);
        public int GetHashCode((int[] A, int[] B) x) => RuntimeHelpers.GetHashCode(x.A) * 31 + RuntimeHelpers.GetHashCode(x.B);
    }

    /// <summary>The sorted union of a body's wild write keys and its callees' wild arrays (each interned), interned: the callees' arrays
    /// joined longest first (equal lengths by content: one order whatever the order they were met in), each pair's union made once in
    /// the solve, then the body's own keys added. Only the serial solve calls it (Summarize).</summary>
    internal int[] WildUnion(HashSet<int> own, List<int[]> wild)
    {
        int[] acc = wild[0];
        if (wild.Count > 1)
        {
            var ops = wild.ToArray();
            Array.Sort(ops, CompareWild);
            acc = ops[0];
            for (int i = 1; i < ops.Length; i++) acc = JoinWild(acc, ops[i]);
        }
        List<int>? extra = null;
        foreach (int k in own) if (Array.BinarySearch(acc, k) < 0) (extra ??= []).Add(k);
        if (extra == null) return Union(acc);
        extra.Sort();
        return Union(Merge(acc, [.. extra]));
    }

    static int CompareWild(int[] a, int[] b)
    {
        if (a.Length != b.Length) return b.Length.CompareTo(a.Length);
        return a.AsSpan().SequenceCompareTo(b);
    }

    int[] JoinWild(int[] a, int[] b)
    {
        if (ReferenceEquals(a, b)) return a;
        if (_wildJoins.TryGetValue((a, b), out var r)) return r;
        r = Merge(a, b);
        r = r.Length == a.Length ? a : r.Length == b.Length ? b : Union(r);
        _wildJoins[(a, b)] = r;
        return r;
    }

    /// <summary>The sorted union of two sorted arrays of distinct keys.</summary>
    static int[] Merge(int[] a, int[] b)
    {
        var r = new int[a.Length + b.Length];
        int i = 0, j = 0, n = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] < b[j]) r[n++] = a[i++];
            else if (b[j] < a[i]) r[n++] = b[j++];
            else { r[n++] = a[i++]; j++; }
        }
        while (i < a.Length) r[n++] = a[i++];
        while (j < b.Length) r[n++] = b[j++];
        if (n != r.Length) Array.Resize(ref r, n);
        return r;
    }

    static readonly string? s_dump = Environment.GetEnvironmentVariable("IL2NATIVE_OWNERS_DUMP");
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_OWNERS_TRACE") == "1";
    /// <summary>The solve phase solves the facts itself (a dump or a trace was asked for); otherwise the first consumer does.</summary>
    internal static bool Eager => s_trace || !string.IsNullOrEmpty(s_dump) || KeepLast;

    /// <summary>For the tests ("// owners:" lines, EndToEnd): solve every round's facts and keep the last round's in Last.</summary>
    public static bool KeepLast;
    public static OwnerFacts? Last;

    static readonly ConditionalWeakTable<ProgramSolution, OwnerFacts> s_of = new();
    readonly ProgramSolution _sol;
    internal ProgramSolution Solution => _sol;
    /// <summary>The take keys the solve found Shared (a take of one is a copy), for the plans' body flows.</summary>
    internal HashSet<int>? FinalTakesShared;
    bool _solved, _top = true;

    OwnerFacts(ProgramSolution sol) { _sol = sol; }

    /// <summary>The facts of a solution, solved on first use (Top before the type sets are solved).</summary>
    public static OwnerFacts Of(ProgramSolution sol)
    {
        OwnerFacts f;
        lock (s_of) f = s_of.GetValue(sol, s => new OwnerFacts(s));
        f.EnsureSolved();
        return f;
    }

    /// <summary>True while every answer is the top (a solve without the type sets: round 0): a
    /// consumer keeps its old rule.</summary>
    public bool IsTop { get { EnsureSolved(); return _top; } }

    void EnsureSolved()
    {
        if (_solved) return;
        lock (this)
        {
            if (_solved) return;
            if (_sol.TypeSetsSolved) { Solve(); _top = false; }
            _solved = true;
            if (!_top && !string.IsNullOrEmpty(s_dump)) System.IO.File.WriteAllText(s_dump, Dump());
        }
    }

    // ------------------------------------------------------------------------------------------------ the solution

    /// <summary>Per key id: why it is Shared (the first site, in the solve's deterministic order), or null: Unique.</summary>
    string?[] _sharedWhy = [];
    readonly Dictionary<MethodDesc, MethodOwners> _methods = new();
    readonly Dictionary<MethodDesc, BodyFlow> _flows = new();
    // (the held bodies' local parts, made once in the solve and kept (FlowLocal); after the solve its flows go, to keep its memory to the
    // summaries and the local parts: a held body's flow is propagated again over its local part when asked, once, under the final facts)
    readonly Dictionary<MethodDesc, FlowLocal> _locals = new();
    readonly Dictionary<MethodDesc, BodyFlow> _askedFlows = new();

    /// <summary>The solve's stage 1 for the owners (Solver.Solve's "flows" mark, after the released types, before the groups): every held
    /// body's local part (FlowLocal), the part that reads the body alone on all cores (each into its own slot, joined in id order: one worker
    /// makes the same table), then the takes, serially in method order (they intern keys).</summary>
    internal static void PrepareFlows(ProgramSolution sol)
    {
        if (!sol.TypeSetsSolved) return;
        OwnerFacts f;
        lock (s_of) f = s_of.GetValue(sol, s => new OwnerFacts(s));
        f.MakeLocals();
    }

    void MakeLocals()
    {
        var methods = _sol.Methods.Items;
        int n = methods.Count;
        var bodies = new FBody?[n];
        for (int i = 0; i < n; i++) if (!_locals.ContainsKey(methods[i])) bodies[i] = _sol.FlatBody(methods[i]);
        var made = new FlowLocal?[n];
        // (the solve's stage 1, on the compile's pool: Work.Each, ME-C.1)
        if (n < 64)
            for (int i = 0; i < n; i++) { if (bodies[i] is { } b) made[i] = new FlowLocal(this, methods[i], b, held: true, takes: false); }
        else
            Il2Native.IL.Ir.Work.Each(n, i =>
            {
                if (bodies[i] is { } b) made[i] = new FlowLocal(this, methods[i], b, held: true, takes: false);
            });
        for (int i = 0; i < n; i++)
            if (made[i] is { } l) { l.FindTakes(); _locals[methods[i]] = l; }
    }

    /// <summary>The held body's local part, made on first use (once per body).</summary>
    FlowLocal? LocalOf(MethodDesc m, FBody? held)
    {
        if (_locals.TryGet(m, out var l)) return l;
        if (held == null) return null;
        return _locals.Put(m, new FlowLocal(this, m, held, held: true));
    }

    BodyFlow? HeldFlow(MethodDesc m)
    {
        if (_flows.TryGetValue(m, out var f)) return f;
        using (Lock())
        {
            if (_askedFlows.TryGet(m, out f)) return f;
            // (in a job: the held body is the solve's (a job plans a copy, FBody.Thaw), and the flow the job's own, made from a local part of
            // its own over it: a shared local part fills itself on first use (its nodes' paths, address keys), which would hold the
            // job's keys (ME-C.1 part five))
            if (JobLayer.InJob) return _locals.TryGetValue(m, out var jl) ? _askedFlows.Put(m, new BodyFlow(new FlowLocal(this, m, jl.B, held: true), solving: false)) : null;
            if (!_locals.TryGetValue(m, out var l)) return null;
            // (the held body's one query flow while the body is the solve's (FlowLocal.Current); after the freeze lowering may have changed
            // it in place: a local part of the body as it is now, once, as the flow made on first ask was before)
            if (_solved && (!_sol.Frozen || l.Current)) return _askedFlows[m] = QueryFlow(l, take: false);
            if (_sol.Frozen) l = new FlowLocal(this, m, l.B, held: true);
            return _askedFlows[m] = new BodyFlow(l, solving: false);
        }
    }

    // (per held body, its one flow under the solved facts (solving: false, the final take keys), made on first ask: the groups' owned
    // stores (Body), HeldFlow and the first plan of the body while it is still the solve's read the same one. A flow is a function of its
    // local part and the solved facts, which do not change after the solve: made again it is this one. A plan after the freeze takes it
    // out (the plan changes the body: Plan.Build bumps its version, so nothing could read it again))
    readonly Dictionary<MethodDesc, BodyFlow> _queryFlows = new();

    BodyFlow QueryFlow(FlowLocal l, bool take)
    {
        if (!_queryFlows.TryGetValue(l.M, out var f) || f.L != l)
        {
            f = new BodyFlow(l, solving: false);
            if (!take) _queryFlows[l.M] = f;
        }
        else if (take) _queryFlows.Remove(l.M);
        return f;
    }

    /// <summary>A plan's flow (Body): the held body's query flow while the body is the solve's (before the freeze, or after it with no
    /// change since, FlowLocal.Current); otherwise a local part of the body as it is, once per plan.</summary>
    BodyFlow PlanFlow(PlanContext c)
    {
        bool held = _locals.TryGetValue(c.Method, out var hl) && hl.B == c.Body;
        // (the held body's shared query flow: never in a job, which plans a copy of the held body or a body of its own (no lock there))
        if (held && (!_sol.Frozen || hl!.Current)) { JobLayer.AssertShared("OwnerFacts.QueryFlow"); return QueryFlow(hl!, take: _sol.Frozen); }
        // (a job's copy of the held body (FBody.Thaw, HeldFrom) is the held body's for the node-id facts (CallTargetsOf, ExactTypes,
        // AddrParamKeys: a copy keeps the ids); its flow is its own, made from a local part of its own)
        if (!held && hl != null && c.Body.HeldFrom == hl.B) held = true;
        return new BodyFlow(new FlowLocal(this, c.Method, c.Body, held: held), solving: false);
    }

    /// <summary>The freeze stage (ProgramSolution.FreezeForJobs): solved, and the shared shape index complete over the keys so far.</summary>
    internal void FreezeForJobs()
    {
        EnsureSolved();
        if (_top) return;
        Extend(_shapes, _sol.Keys.SharedCount);
    }
    readonly HashSet<MethodDesc> _external = new();
    internal (long Ms, long Bytes, int Bodies, int Flows, int Iterations, int Keys, int Shared, int Stores, long PeakMb) Stats;

    public bool Unique(int key)
    {
        EnsureSolved();
        if (_top) return false;
        key = CanonKey(key);
        return key >= 0 && (key >= _sharedWhy.Length ? !NewKeyShared(key) : _sharedWhy[key] == null);
    }

    /// <summary>A key interned after the solve (a later pass named it): no store of it was seen by the solve unless it
    /// aliases a key that was: Unique only when it is a struct's inline key.</summary>
    bool NewKeyShared(int key) => !IsInlineKey(_sol.Keys[key]);

    /// <summary>Why the key is Shared (the first site the solve found), or null.</summary>
    public string? SharedWhy(int key) { if (_top) return "top"; key = CanonKey(key); return key >= 0 && key < _sharedWhy.Length ? _sharedWhy[key] : "interned after the solve"; }

    public KeyEdge Edge(int key)
    {
        EnsureSolved();
        if (_top || key < 0 || key >= _sol.Keys.Count) return KeyEdge.Owning;
        var k = _sol.Keys[key];
        if (k.Kind == KeyKind.Field && k.Target is FieldDesc f && _sol.GroupFacts is { } g && (g.UpPart.ContainsKey(f) || g.ListUps.Contains(f))) return KeyEdge.Back;
        if (k.Kind == KeyKind.Static && k.Target is FieldDesc sf && _sol.Persistent(sf)) return KeyEdge.Frozen;
        if (k.Kind == KeyKind.Field && ProgramBorrows.Of(_sol).InitOnly(k)) return KeyEdge.Frozen;
        return KeyEdge.Owning;
    }

    public MethodOwners Method(MethodDesc m)
    {
        EnsureSolved();
        if (_top) return MethodOwners.Top;
        return _methods.TryGetValue(m, out var o) ? o : MethodOwners.Top;
    }


    /// <summary>After the solve, one lock for everything that makes or asks a body flow (Body, BodyOwners' queries,
    /// HeldFlow, MayAlias, Conflicts) outside the lowering jobs: a flow interns keys and joins sets in the solution's pools, which
    /// are not thread-safe. Taken through Lock, which a job skips (below).</summary>
    internal readonly object Gate = new();

    /// <summary>The Gate, taken outside the lowering jobs (the solve's stage 1 and the freeze stage, where flows share the solution's
    /// pools and key table). In a job it is not: the job's flows are its own (PlanFlow over its own body, a held body's flow in its own
    /// layer), its keys and memo entries its own (KeyTable, JobLayer), its sets its worker's (WorkerPools), and what it reads of the
    /// solve is frozen; so no lock is on the path every method takes (ME-C.1 part six).</summary>
    internal GateLock Lock() => new(JobLayer.InJob ? null : Gate);

    internal readonly struct GateLock : IDisposable
    {
        readonly object? _gate;
        public GateLock(object? gate) { _gate = gate; if (gate != null) System.Threading.Monitor.Enter(gate); }
        public void Dispose() { if (_gate != null) System.Threading.Monitor.Exit(_gate); }
    }

    /// <summary>The values of a plan's body, memoized per plan. The body may be the planner's (inlined, canonicalized):
    /// its values are worked out against the solved summaries.</summary>
    public BodyOwners Body(PlanContext ctx)
    {
        EnsureSolved();
        if (_top) return BodyOwners.Top;
        // (the held body's query flow when the body is the held one and still the solve's (asked inside the solve: the groups' owned
        // stores; or a plan of a body no pass changed since, Body.Version); lowering takes the held body and changes it in place (inlined,
        // devirtualized), so a plan of a changed body makes a local part of its own, once per plan; held as before: the same object)
        // (the memo is the plan's own (PlanContext.Owners): no table shared between jobs)
        if (ctx.Owners is BodyOwners o) return o;
        using (Lock()) return (BodyOwners)(ctx.Owners ??= new BodyOwners(this, PlanFlow(ctx)));
    }

    /// <summary>The body flow the solve made for a held body (tests, the dump), or null.</summary>
    /// <summary>The take shape for any key, shared or not, from the whole-program solve without a plan (IOwnershipFacts.TakeAt forwards here): the same answer as BodyOwners.TakeOverwrite, for a node of the
    /// method's held body (null for any other node).</summary>
    public FNode? TakeOverwrite(MethodDesc m, FNode load)
    {
        EnsureSolved();
        if (_top) return null;
        using (Lock()) return HeldFlow(m) is { } f && f.Holds(load) ? f.TakeOverwrite(load) : null;
    }

    public IEnumerable<(FNode Call, SlotRef Slot)> CallTakes(MethodDesc m, FNode load)
    {
        EnsureSolved();
        if (_top) return [];
        using (Lock()) return HeldFlow(m) is { } f && f.Holds(load) ? new List<(FNode Call, SlotRef Slot)>(f.CallTakes(load)) : [];
    }

    internal BodyOwners? HeldBody(MethodDesc m) { using (Lock()) return HeldFlow(m) is { } f ? new BodyOwners(this, f) : null; }

    // ------------------------------------------------------------------------------------------------ keys

    readonly Dictionary<TypeDesc, int[]> _inner = new();
    readonly Dictionary<FieldDesc, int> _fieldKeys = new();
    readonly Dictionary<TypeDesc, int> _elemKeys = new();
    readonly Dictionary<int, Prov> _keyProv = new();

    internal int FieldKey(FieldDesc f)
    {
        if (_fieldKeys.TryGet(f, out int k)) return k;
        return _fieldKeys.Put(f, _sol.Keys.Intern(f.IsStatic ? MemKey.Static(f) : MemKey.Field(f)));
    }

    internal int ElemKey(TypeDesc e)
    {
        if (_elemKeys.TryGet(e, out int k)) return k;
        return _elemKeys.Put(e, _sol.Keys.Intern(MemKey.Elem(e)));
    }

    /// <summary>{Key(k)}, made once per key.</summary>
    internal Prov KeyProv(int key)
    {
        if (_keyProv.TryGet(key, out var p)) return p;
        return _keyProv.Put(key, new Prov(_sol.Pool.Of(key), 0, false));
    }

    /// <summary>The keys of the counted reference fields inside a struct, recursively (where a struct's references live).</summary>
    internal int[] InnerKeys(TypeDesc structType)
    {
        if (_inner.TryGet(structType, out var r)) return r;
        _inner.Put(structType, []);   // (a recursive struct cannot exist; a guard all the same)
        var l = new List<int>();
        if (structType is DefType dt)
            foreach (var f in dt.GetFields())
            {
                if (f.IsStatic || f.FieldType.IsByRef || f.FieldType.IsPointer || f.FieldType.IsFunctionPointer || !Kinds.Counted(f.FieldType)) continue;
                if (IsStructType(f.FieldType)) l.AddRange(InnerKeys(f.FieldType));
                else l.Add(FieldKey(f));
            }
        return _inner.Put(structType, [.. l.Distinct().OrderBy(x => x)]);
    }

    /// <summary>A struct-typed key: its "object" is inline in its container, so it is never Shared (2.3: copies of a
    /// struct are copies; the references inside it are its inner keys').</summary>
    static bool IsInlineKey(MemKey k) => IsStructType(KeyType(k));

    /// <summary>Kinds.Counted of a type that is not open (an open one: not known, false).</summary>
    internal static bool Counted(TypeDesc? t) => t != null && !t.IsGenericParameter && !t.IsSignatureVariable
        && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && Kinds.Counted(t);

    /// <summary>A struct type (not open: a typical field's type may be a type variable, which says nothing).</summary>
    internal static bool IsStructType(TypeDesc? t) => t != null && !t.IsGenericParameter && !t.IsSignatureVariable
        && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && Kinds.IsStruct(t);

    internal static TypeDesc? KeyType(MemKey k) => k.Kind switch
    {
        KeyKind.Field or KeyKind.Static => ((FieldDesc)k.Target!).FieldType,
        KeyKind.Elem or KeyKind.Slot => (TypeDesc)k.Target!,
        _ => null,
    };

    /// <summary>Two keys may name the same slot, by type (RefStores' rule as the type sets apply it).</summary>
    internal bool KeysMayAlias(int a, int b)
    {
        if (a == b) return true;
        if (a < 0 || b < 0) return true;
        return _sol.OwnersKeysMayAlias(CanonKey(_sol.Keys[a]), CanonKey(_sol.Keys[b]));
    }

    /// <summary>A field's or a static's key as the summaries and this solve name it, by its typical definition: TypeSets and
    /// Groups key a field of an instantiated type (and a holder's field, HolderKey) by the instantiated field, the same slots.</summary>
    internal static MemKey CanonKey(MemKey k) => k.Target is FieldDesc f && (k.Kind == KeyKind.Field && (k.Index != 0 || !ReferenceEquals(f, f.GetTypicalFieldDefinition())) || k.Kind == KeyKind.Static && !ReferenceEquals(f, f.GetTypicalFieldDefinition()))
        ? (k.Kind == KeyKind.Static ? MemKey.Static(f) : MemKey.Field(f)) : k;

    /// <summary>The id of the key's canonical form (itself for every key but an instantiated field's or a holder's).</summary>
    internal int CanonKey(int k)
    {
        if (k < 0 || k >= _sol.Keys.Count) return k;
        var mk = _sol.Keys[k];
        var c = CanonKey(mk);
        return c == mk ? k : _sol.Keys.Intern(c);
    }

    readonly Dictionary<int, int[]> _aliasesOfSlot = new();

    /// <summary>Every key a store through a ref of this Slot key may write (the keys of its type and its views), itself
    /// included; struct keys are expanded to their inner keys by the caller.</summary>
    int[] AliasesOf(int slotKey)
    {
        // (in a job with keys of its own (KeyTable: ids from the frozen count up): over the frozen keys and the job's as they stand, not
        // a memo, whose entry would miss the job's later keys; else memoised, in the job's layer in a job (JobLayer))
        if (_sol.Keys.Count > _sol.Keys.SharedCount) return AliasesByShape(slotKey);
        if (_aliasesOfSlot.TryGet(slotKey, out var r)) return r;
        return _aliasesOfSlot.Put(slotKey, AliasesByShape(slotKey));
    }

    /// <summary>What KeysMayAlias reads of a canonical key besides its identity: its kind, the type its slot holds and the type
    /// that contains it (TypeSets.KeysMayAlias0, ReinterpretAliases' ContainerOf). Keys of one shape alias the same keys.</summary>
    readonly record struct AliasShape(KeyKind Kind, object? Held, object? Container);

    static AliasShape ShapeOf(MemKey k) => k.Kind switch
    {
        KeyKind.Field or KeyKind.Static => new(k.Kind, ((FieldDesc)k.Target!).FieldType, ((FieldDesc)k.Target!).OwningType),
        _ => new(k.Kind, k.Target, null),
    };

    /// <summary>The keys of AliasesOf's kinds by shape, in key order, extended as keys are added; each key's canonical form. The shared
    /// index covers the shared keys (made complete before the jobs, IndexKeys); a job's own keys are in the job's own index.</summary>
    sealed class ShapeIndex(int first)
    {
        public readonly int First = first;
        public readonly Dictionary<AliasShape, List<int>> ByShape = new();
        public readonly List<MemKey> Canon = [];
        public int UpTo => First + Canon.Count;
    }
    readonly ShapeIndex _shapes = new(0);

    void Extend(ShapeIndex x, int to)
    {
        for (int id = x.UpTo; id < to; id++)
        {
            var mk = _sol.Keys[id];
            var c = CanonKey(mk);
            x.Canon.Add(c);
            if (mk.Kind is not (KeyKind.Field or KeyKind.Static or KeyKind.Elem or KeyKind.Slot)) continue;
            var sh = ShapeOf(c);
            if (!x.ByShape.TryGetValue(sh, out var l)) x.ByShape[sh] = l = [];
            l.Add(id);
        }
    }

    /// <summary>Before the jobs (ProgramSolution.Jobs): the shared shape index complete over the frozen keys, and the alias answers made
    /// before it let go (an entry made over fewer keys than the freeze's is not what it would be after it).</summary>
    internal void IndexKeys()
    {
        if (_top) return;
        Extend(_shapes, _sol.Keys.SharedCount);
        _aliasesOfSlot.Clear();
    }

    /// <summary>AliasesOf's answer by shapes (the same list): each shape of keys asked once, through a key of it, and the keys
    /// whose canonical form is the slot's own (KeysMayAlias' identity) added whatever their shape says.</summary>
    int[] AliasesByShape(int slotKey)
    {
        // (off a job the shared index is extended to every key; in a job it is complete (IndexKeys) and only read, and the job's own keys
        // are in its own index)
        if (!JobLayer.InJob) Extend(_shapes, _sol.Keys.Count);
        var own = JobLayer.Own(_shapes, () => new ShapeIndex(_sol.Keys.SharedCount));
        if (own != null) Extend(own, _sol.Keys.Count);
        MemKey CanonOf(int k) => k < _shapes.UpTo ? _shapes.Canon[k] : own!.Canon[k - own.First];
        var slotCanon = slotKey >= 0 && slotKey < _sol.Keys.Count ? CanonOf(slotKey) : default;
        var r = new List<int>();
        void Shape(List<int> keys, List<int>? more)
        {
            int rep = -1;
            foreach (int k in keys) if (k != slotKey && CanonOf(k) != slotCanon) { rep = k; break; }
            if (rep < 0 && more != null) foreach (int k in more) if (k != slotKey && CanonOf(k) != slotCanon) { rep = k; break; }
            bool shapeAliases = rep >= 0 && KeysMayAlias(rep, slotKey);
            foreach (int k in keys)
                if (k != slotKey && (shapeAliases || CanonOf(k) == slotCanon)) r.Add(k);
            if (more != null)
                foreach (int k in more)
                    if (k != slotKey && (shapeAliases || CanonOf(k) == slotCanon)) r.Add(k);
        }
        foreach (var (sh, keys) in _shapes.ByShape) Shape(keys, own != null && own.ByShape.TryGetValue(sh, out var m) ? m : null);
        if (own != null) foreach (var (sh, keys) in own.ByShape) if (!_shapes.ByShape.ContainsKey(sh)) Shape(keys, null);
        r.Sort();
        r.Insert(0, slotKey);
        return [.. r];
    }

    // ------------------------------------------------------------------------------------------------ the solve

    /// <summary>A method is called from places the solve cannot see (TypeSets' external parameters: roots no IR edge reaches,
    /// address-taken methods, finalizers, Il2Native.Runtime's methods the generated code calls): its parameters are Unknown.</summary>
    internal bool External(MethodDesc m) => _external.Contains(m);

    internal MethodOwners? Solved(MethodDesc m) => _methods.TryGetValue(m, out var o) ? o : null;

    static readonly int[] s_pWhy = new int[128]; static readonly int[] s_pW = new int[4]; static long s_pWg, s_pProvG, s_pPkG; static readonly int[] s_pRunHist = new int[26]; static long s_pReplays;
    void Solve()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long bytes0 = GC.GetAllocatedBytesForCurrentThread();
        var S = _sol;
        var methods = S.Methods.Items;
        foreach (var m in methods) if (S.OwnersExternal(m)) _external.Add(m);
        var bodies = new Dictionary<MethodDesc, FBody>();
        foreach (var m in methods) if (S.FlatBody(m) is { } b) bodies[m] = b;

        // the call graph over the held bodies, callees first: the solution's shared one (CallGraph: the summaries' calls and the
        // virtual calls' targets, its components by one Tarjan), for the results' fixed point
        int n = methods.Count;
        var graph = S.CallGraph;
        var comps = graph.Components;
        // (the take keys that may not be taken: the outer iteration of 2.4. A taken value is detached only while its key
        // is Unique, which the stores of such values decide; the Shared set only grows from one pass to the next. A later
        // pass makes again only the bodies with such a take and the callers of a summary that changed)
        Il2Native.IL.Lower.PhaseLog.Mark("      o: setup");
        var takesShared = new HashSet<int>();
        int iterations = 0, flowsMade = 0;
        HashSet<int>? dirty = null;
        // (made once for every pass, R4: a member's component tag is its component's whatever pass set it, its runs are reset when its
        // component starts, the queue is empty and no member queued between components, and the ranks are set per component)
        var inComp = new int[n];
        var runs = new int[n];
        var queued = new bool[n];
        // (a member a changed callee would run a 26th time is capped instead: its summary is the conservative one, made once, and its
        // flow is made again when its component is done, against its callees' final summaries)
        var capped = new bool[n];
        var cappedNow = new List<int>();
        int cappedCount = 0;
        var rank = new int[n];
        // PROBE: per-component time and level (a component's level: 1 + the highest level of a callee in another component)
        var pLevel = new int[comps.Length]; var compOf = new int[n]; for (int ci = 0; ci < comps.Length; ci++) foreach (int i in comps[ci]) compOf[i] = ci;
        for (int ci = 0; ci < comps.Length; ci++) { int lv = 0; foreach (int i in comps[ci]) foreach (int c in graph.Callees(i)) if (compOf[c] != ci) lv = Math.Max(lv, pLevel[compOf[c]] + 1); pLevel[ci] = lv; }
        var pTicks = new long[comps.Length]; long pAll = 0;
        for (; ; )
        {
            iterations++;
            for (int ci = 0; ci < comps.Length; ci++)
            {
                long pt0 = System.Diagnostics.Stopwatch.GetTimestamp();
                try {
                var comp = comps[ci];
                if (dirty != null && !AnyDirty(comp, dirty)) continue;
                foreach (int i in comp) { inComp[i] = ci + 1; runs[i] = 0; capped[i] = false; }
                RankCallees(comp, graph, inComp, ci + 1, rank);
                var order = new int[comp.Length];
                foreach (int i in comp) order[rank[i]] = i;
                // (a component's members to their fixed point, in sweeps over its members in rank order (callees before callers
                // where the cycle allows): a member runs in a sweep when the summary of a callee in the component changed since its
                // last run; one whose callee later in the order changed waits for the next sweep, so the changes of a sweep's back
                // edges are taken in one run (a worklist ran it again after each, and a member called from many places in a large
                // component ran once per callee's change: 80 of f449's members reached the cap that way). Wide from its eighth run,
                // at most 25 runs. A member due a 26th run is capped: its summary becomes Capped's, everything written, stored and
                // unknown, which no callee's summary can change, so it never runs again in this pass. A callee starts at its bottom
                // (BodyFlow.Callee), so a summary left where a run stopped would be below the fixed point: the cap must go up, never stop)
                foreach (int i in comp) if (dirty == null || dirty.Contains(i)) queued[i] = true;
                for (bool again = true; again; )
                {
                  again = false;
                  foreach (int i in order)
                  {
                    if (!queued[i]) continue;
                    queued[i] = false;
                    var m = methods[i];
                    var before = _methods.GetValueOrDefault(m);
                    MethodOwners mo;
                    if (runs[i] >= 25)
                    {
                        mo = Capped(m);
                        capped[i] = true;
                        cappedNow.Add(i);
                        cappedCount++;
                    }
                    else if (bodies.TryGetValue(m, out var body))
                    {
                        // (the body's local part once, its propagation per run: the flow it replaces gives its arrays)
                        var flow = new BodyFlow(LocalOf(m, body)!, solving: true, takesShared, wide: runs[i] >= 8, recycle: _flows.GetValueOrDefault(m));
                        flowsMade++;
                        _flows[m] = flow;
                        mo = flow.Summarize();
                    }
                    else mo = Unheld(m);
                    runs[i]++;
                    bool changed = before == null || !SameResultButWrites(before, mo);
                    if (Il2Native.IL.Lower.PhaseLog.On && before != null && changed && comp.Length > 20)
                    {
                        int why = 0;
                        if (before.ResultIsolated != mo.ResultIsolated) why |= 1;
                        if (!before.ResultProv.Equals(mo.ResultProv)) why |= 2;
                        if (!Equals(before.ResultPath, mo.ResultPath)) why |= 4;
                        if (before.StoredParams != mo.StoredParams || before.StoresUnknown != mo.StoresUnknown) why |= 8;
                        if (!(before.ParamKeys.Length == mo.ParamKeys.Length && before.ParamKeys.AsSpan().SequenceEqual(mo.ParamKeys))) why |= 16;
                        if (!SameSlots(before.Takes, mo.Takes)) why |= 32;
                        if (!SameWrites(before, mo)) why |= 64;
                        s_pWhy[why]++;
                        if ((why & 64) != 0) { int bw = before.WildKeys?.Length ?? -before.Writes.Count, aw = mo.WildKeys?.Length ?? -mo.Writes.Count; s_pW[(bw >= 0 ? 0 : 2) + (aw >= 0 ? 0 : 1)]++; if (aw >= 0 && bw >= 0) s_pWg += aw - bw; }
                        if ((why & 2) != 0) { s_pProvG += mo.ResultProv.Keys.Count - before.ResultProv.Keys.Count; }
                        if ((why & 16) != 0) { for (int q = 0; q < mo.ParamKeys.Length && q < before.ParamKeys.Length; q++) s_pPkG += mo.ParamKeys[q].Count - before.ParamKeys[q].Count; }
                        s_pRunHist[Math.Min(runs[i], 25)]++;
                    }
                    if (before != null) mo.ParamProv = before.ParamProv;
                    _methods[m] = mo;
                    if (dirty != null && (changed || !SameWrites(before!, mo))) foreach (int c in graph.Callers(i)) dirty.Add(c);
                    if (!changed) continue;
                    if (graph.SelfLoop(i) && !capped[i]) { queued[i] = true; again = true; }
                    foreach (int c in graph.Callers(i)) if (inComp[c] == ci + 1 && !capped[c] && !queued[c]) { queued[c] = true; if (rank[c] <= rank[i]) again = true; }
                  }
                }
                SolveWrites(order, ci + 1, methods, graph, inComp, rank, capped, queued, dirty);
                // (a capped member's flow, its stores and takes for the Shared solve, made against its callees' final summaries)
                foreach (int i in cappedNow)
                {
                    var m = methods[i];
                    if (!bodies.TryGetValue(m, out var body)) continue;
                    var flow = new BodyFlow(LocalOf(m, body)!, solving: true, takesShared, wide: true, recycle: _flows.GetValueOrDefault(m));
                    flowsMade++;
                    _flows[m] = flow;
                    flow.Summarize();
                }
                cappedNow.Clear();
                } finally { long d = System.Diagnostics.Stopwatch.GetTimestamp() - pt0; pTicks[ci] += d; pAll += d; }
            }
            Il2Native.IL.Lower.PhaseLog.Mark("      o: components");
            SolveParamProv(methods);
            Il2Native.IL.Lower.PhaseLog.Mark("      o: param prov");
            var shared = SolveShared(methods, bodies);
            Il2Native.IL.Lower.PhaseLog.Mark("      o: shared");
            _sharedWhy = shared;
            // (a take of a key now Shared is no take: again with it Key(k), until no take key changes; from the fourth pass
            // every take key is taken as a copy)
            var nowShared = new HashSet<int>();
            foreach (var f in _flows.Values) foreach (int k in f.TakeKeys) if ((iterations >= 4 || shared[k] != null) && takesShared.Add(k)) nowShared.Add(k);
            if (nowShared.Count == 0) break;
            dirty = [];
            for (int i = 0; i < n; i++) if (_flows.TryGetValue(methods[i], out var f) && f.TakeKeys.Any(nowShared.Contains)) dirty.Add(i);
            if (iterations > 5) break;
        }
        FinalTakesShared = takesShared;
        Il2Native.IL.Lower.PhaseLog.Mark("      o: takes");
        if (Il2Native.IL.Lower.PhaseLog.On)
        {
            int maxL = 0; foreach (int l in pLevel) maxL = Math.Max(maxL, l);
            var perLevelMax = new long[maxL + 1]; var perLevelSum = new long[maxL + 1]; var cnt = new int[maxL + 1];
            for (int ci = 0; ci < comps.Length; ci++) { int l = pLevel[ci]; perLevelMax[l] = Math.Max(perLevelMax[l], pTicks[ci]); perLevelSum[l] += pTicks[ci]; cnt[l]++; }
            long crit = 0; foreach (var x in perLevelMax) crit += x;
            // the longest weighted path through the component DAG
            var path = new long[comps.Length]; long longest = 0; int big = 0;
            for (int ci = 0; ci < comps.Length; ci++) { long b = 0; foreach (int i in comps[ci]) foreach (int c in graph.Callees(i)) if (compOf[c] != ci) b = Math.Max(b, path[compOf[c]]); path[ci] = b + pTicks[ci]; longest = Math.Max(longest, path[ci]); if (pTicks[ci] > pTicks[big]) big = ci; }
            double ms(long t) => t * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            Console.Error.WriteLine("probe owners why: " + string.Join(" ", Enumerable.Range(0, 128).Where(w => s_pWhy[w] > 0).Select(w => $"{w}={s_pWhy[w]}")) + $" | writes wild>wild {s_pW[0]} wild>list {s_pW[1]} list>wild {s_pW[2]} list>list {s_pW[3]} wildgrow {s_pWg} | provgrow {s_pProvG} pkgrow {s_pPkG} | runs " + string.Join(" ", s_pRunHist));
            Console.Error.WriteLine($"probe owners: comps {comps.Length} levels {maxL + 1} loop {ms(pAll):F0} ms, sum of level maxima {ms(crit):F0} ms, longest path {ms(longest):F0} ms, biggest comp {comps[big].Length} members {ms(pTicks[big]):F0} ms");
        }
        _wildJoins.Clear();
        _wildJoins.TrimExcess();

        foreach (var m in methods) if (_methods.TryGetValue(m, out var mo)) { var fm = m; mo._finish = w => FinishWrites(fm, w); }
        int sharedCount = 0;
        foreach (var x in _sharedWhy) if (x != null) sharedCount++;
        int storeCount = 0;
        foreach (var f in _flows.Values) storeCount += f.Stores.Count;
        Stats = (clock.ElapsedMilliseconds, GC.GetAllocatedBytesForCurrentThread() - bytes0, bodies.Count, flowsMade, iterations, _sharedWhy.Length, sharedCount,
            storeCount, System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 >> 20);
        // (a held body no run made a flow of still gets its local part, for the queries after the solve)
        foreach (var (m, b) in bodies) LocalOf(m, b);
        Il2Native.IL.Lower.PhaseLog.Mark("      o: end");
        _flows.Clear();
        _flows.TrimExcess();
        if (s_trace) Console.Error.WriteLine($"owners: {Stats.Bodies} bodies, {Stats.Flows} body flows, {Stats.Iterations} take passes, {Stats.Keys} keys ({Stats.Shared} Shared, {Stats.Keys - Stats.Shared} Unique), {Stats.Stores} heap stores, {cappedCount} capped runs; {Stats.Ms} ms, {Stats.Bytes >> 20} MB allocated, peak working set {Stats.PeakMb} MB");
    }

    /// <summary>The members of a component in the order a depth-first walk over its calls finishes them (callees before their
    /// callers where the cycle allows), so a worklist taken in that order settles in few runs.</summary>
    static void RankCallees(int[] comp, CallGraph graph, int[] inComp, int tag, int[] rank)
    {
        int next = 0;
        var seen = new HashSet<int>();
        var stack = new Stack<(int FNode, int Edge)>();
        foreach (int r in comp)
        {
            if (!seen.Add(r)) continue;
            stack.Push((r, 0));
            while (stack.Count > 0)
            {
                var (v, e) = stack.Pop();
                var l = graph.Callees(v);
                while (e < l.Length && (inComp[l[e]] != tag || seen.Contains(l[e]))) e++;
                if (e < l.Length) { stack.Push((v, e + 1)); seen.Add(l[e]); stack.Push((l[e], 0)); }
                else rank[v] = next++;
            }
        }
    }

    /// <summary>The Writes of a component's members to their fixed point, once the rest of their summaries are (Solve): a member whose
    /// callee's Writes changed has its body's write log replayed (BodyFlow.ReplayWrites: what a new flow would write, its values' paths
    /// being the same), its callers in the component queued when its own change. Writes only grow (slots, then past the cap their keys);
    /// a member replayed 64 times without settling writes anything (MethodOwners.Top's Writes), as a capped member does.</summary>
    void SolveWrites(int[] order, int tag, IReadOnlyList<MethodDesc> methods, CallGraph graph, int[] inComp, int[] rank, bool[] capped, bool[] queued,
        HashSet<int>? dirty)
    {
        foreach (int i in order) if (!capped[i] && _flows.ContainsKey(methods[i])) queued[i] = true;
        Dictionary<int, int>? replays = null;
        var scratch = new MethodOwners();
        for (bool again = true; again; )
        {
          again = false;
          foreach (int i in order)
          {
            if (!queued[i]) continue;
            queued[i] = false;
            var m = methods[i];
            var mo = _methods[m];
            if (capped[i] || !_flows.TryGetValue(m, out var flow)) continue;
            replays ??= [];
            int r = replays.GetValueOrDefault(i) + 1;
            replays[i] = r;
            s_pReplays++;
            if (r > 64) { scratch.Writes = MethodOwners.Top.Writes; scratch.WildKeys = null; }
            else flow.ReplayWrites(scratch);
            if (SameWrites(mo, scratch)) continue;
            mo.Writes = scratch.Writes;
            mo.WildKeys = scratch.WildKeys;
            if (r > 64) capped[i] = true;
            if (dirty != null) foreach (int c in graph.Callers(i)) dirty.Add(c);
            if (graph.SelfLoop(i) && !capped[i]) { queued[i] = true; again = true; }
            foreach (int c in graph.Callers(i)) if (inComp[c] == tag && !capped[c] && !queued[c] && _flows.ContainsKey(methods[c])) { queued[c] = true; if (rank[c] <= rank[i]) again = true; }
          }
        }
    }

    static bool AnyDirty(int[] comp, HashSet<int> dirty)
    {
        foreach (int i in comp) if (dirty.Contains(i)) return true;
        return false;
    }

    static bool SameResultButWrites(MethodOwners a, MethodOwners b) => a.ResultIsolated == b.ResultIsolated &&
        a.ResultProv.Equals(b.ResultProv) && Equals(a.ResultPath, b.ResultPath) && a.StoredParams == b.StoredParams && a.StoresUnknown == b.StoresUnknown
        && a.ParamKeys.Length == b.ParamKeys.Length && a.ParamKeys.AsSpan().SequenceEqual(b.ParamKeys) && SameSlots(a.Takes, b.Takes);

    /// <summary>Two summaries' Writes are the same list: past the cap both are one wild entry per key of their sorted keys (Summarize), so
    /// their key arrays compared (each interned: one array when equal); otherwise entry by entry.</summary>
    static bool SameWrites(MethodOwners a, MethodOwners b) => a.WildKeys is { } ak && b.WildKeys is { } bk && a._finish == null && b._finish == null
        ? ReferenceEquals(ak, bk) || ak.AsSpan().SequenceEqual(bk) : SameSlots(a.Writes, b.Writes);

    static bool SameSlots(IReadOnlyList<SlotRef> a, IReadOnlyList<SlotRef> b)
    {
        if (a.Count != b.Count) return false;
        var eq = EqualityComparer<SlotRef>.Default;
        for (int i = 0; i < a.Count; i++) if (!eq.Equals(a[i], b[i])) return false;
        return true;
    }

    static T[] Filled<T>(T v, int n) { var a = new T[n]; Array.Fill(a, v); return a; }

    /// <summary>The summary of a member capped in the solve (25 runs and a callee changed again): the conservative answer, as
    /// for a method outside the solution (MethodOwners.Top: its result unknown, it writes anything, stores every parameter
    /// anywhere, takes nothing), with its own parameter arrays (SolveParamProv fills ParamProv in place).</summary>
    static MethodOwners Capped(MethodDesc m)
    {
        int np = m.Signature.Length + (m.Signature.IsStatic ? 0 : 1);
        var top = MethodOwners.Top;
        return new MethodOwners
        {
            ResultProv = top.ResultProv,
            Writes = top.Writes,
            StoredParams = top.StoredParams,
            StoresUnknown = top.StoresUnknown,
            ParamKeys = Filled(IdSet.Empty, np),
            ParamProv = Filled(Prov.Top, np),
        };
    }

    /// <summary>A covered method whose body is not held (an ILLink stub, a body let go): what its summary says.</summary>
    MethodOwners Unheld(MethodDesc m)
    {
        int np = m.Signature.Length + (m.Signature.IsStatic ? 0 : 1);
        var su = _sol.Summary(m);
        // (a stub that only returns its constant stores nothing; any other unheld body may store any parameter anywhere)
        bool stub = su is { Stores.Count: 0, WildStores: false, CallsUnknown: false, Calls.Count: 0, SlotCalls.Count: 0 };
        return new MethodOwners
        {
            ResultProv = stub ? Prov.Detached : Prov.Top,
            StoredParams = stub ? 0 : ~0u,
            StoresUnknown = stub ? 0 : ~0u,
            ParamKeys = Filled(IdSet.Empty, np),
            ParamProv = Filled(Prov.Top, np),
        };
    }

    /// <summary>ParamProv: the join of every call site's argument provenance, in the caller's resolved terms (its
    /// Arg atoms through its own ParamProv); Unknown for a method called from where the solve cannot see. A worklist over
    /// callers; sets only grow.</summary>
    void SolveParamProv(IReadOnlyList<MethodDesc> methods)
    {
        var pool = _sol.Pool;
        foreach (var m in methods)
            if (_methods.TryGetValue(m, out var mo))
            {
                int np = m.Signature.Length + (m.Signature.IsStatic ? 0 : 1);
                mo.ParamProv = Filled(External(m) || !_flows.ContainsKey(m) && mo.StoredParams == ~0u ? Prov.Top : Prov.Detached, np);
            }
        var callersOf = new Dictionary<MethodDesc, List<MethodDesc>>();
        foreach (var (m, f) in _flows)
            foreach (var p in f.Passes)
                foreach (var t in p.Callees)
                {
                    if (!callersOf.TryGetValue(t, out var l)) callersOf[t] = l = [];
                    if (l.Count == 0 || l[^1] != m) l.Add(m);
                }
        var work = new Queue<MethodDesc>(_flows.Keys);
        var queued = new HashSet<MethodDesc>(_flows.Keys);
        while (work.Count > 0)
        {
            var m = work.Dequeue(); queued.Remove(m);
            var f = _flows[m];
            var mine = _methods[m].ParamProv;
            foreach (var p in f.Passes)
            {
                var ap = Resolve(p.Prov, mine);
                foreach (var t in p.Callees)
                {
                    if (!_methods.TryGetValue(t, out var to) || p.Param >= to.ParamProv.Length) continue;
                    var old = to.ParamProv[p.Param];
                    var nw = old.Join(ap, pool);
                    if (nw.Equals(old)) continue;
                    to.ParamProv[p.Param] = nw;
                    if (_flows.ContainsKey(t) && queued.Add(t)) work.Enqueue(t);
                }
            }
        }
    }

    /// <summary>A provenance with its Arg atoms replaced by the parameters' provenances.</summary>
    internal Prov Resolve(Prov p, Prov[]? paramProv)
    {
        if (p.Args == 0) return p;
        var r = new Prov(p.Keys, 0, p.Unknown);
        for (int i = 0; i < 32; i++)
            if ((p.Args & (1u << i)) != 0)
                r = paramProv == null || i >= paramProv.Length ? new Prov(r.Keys, 0, true) : r.Join(paramProv[i], _sol.Pool);
        return r;
    }

    /// <summary>2.3: the keys that may hold an object some other heap slot holds too, each with the first site found.</summary>
    string?[] SolveShared(IReadOnlyList<MethodDesc> methods, Dictionary<MethodDesc, FBody> bodies)
    {
        var S = _sol;
        var why = new List<Why?>();
        void Share(int k, Why reason)
        {
            if (k < 0) return;
            while (why.Count <= k) why.Add(null);
            if (why[k] != null || IsInlineKey(S.Keys[k])) return;
            why[k] = reason;
        }
        void ShareStored(int k, Why reason)
        {
            // (a struct key's references are its inner keys'; a Slot key is every key a ref of its type may name)
            if (k < 0) return;
            var mk = S.Keys[k];
            // (an element store may be into an array of a narrower element type viewed as this one: covariance)
            if (mk.Kind is KeyKind.Slot or KeyKind.Elem) { foreach (int a in AliasesOf(k)) ShareOne(a, reason); return; }
            ShareOne(k, reason);
        }
        void ShareOne(int k, Why reason)
        {
            if (KeyType(S.Keys[k]) is { } t && IsStructType(t)) { foreach (int ik in InnerKeys(t)) Share(ik, reason); return; }
            Share(k, reason);
        }
        foreach (var m in methods)
        {
            if (!_flows.TryGetValue(m, out var f)) continue;
            var mine = _methods[m].ParamProv;
            // rule 1: a store of an object still held elsewhere (Arg atoms through ParamProv), and every key it is held under
            foreach (var st in f.Stores)
            {
                if (st.Value == null) continue;
                var p = Resolve(st.Prov, mine);
                if (p.Keys.IsEmpty && !p.Unknown) continue;
                var reason = new Why(p.Unknown ? "copy of an unknown value at " : "copy at ", m, st.Site);
                foreach (int k in st.Keys) ShareStored(k, reason);
                foreach (int j in p.Keys.Items) ShareStored(j, reason);
            }
            // rule 2: one object stored twice (two store sites of one class, or one that may run twice for one value)
            foreach (var (k, site) in f.DoubleStores) ShareStored(k, new Why("stored twice at ", m, site));
            // rule 3: a block copy of references between live arrays
            foreach (var (k, site) in f.Copies)
            {
                if (k >= 0) { ShareStored(k, new Why("block copy at ", m, site)); continue; }
                // (an Array the copy's types do not name: every element key)
                var aw = new Why("block copy of an Array at ", m, site);
                for (int e = 0; e < S.Keys.Count; e++) if (S.Keys[e].Kind == KeyKind.Elem) ShareOne(e, aw);
            }
        }
        // rule 5: what the solve cannot place
        var rawWhy = new Why("a reference stored through a raw pointer");
        if (S.OwnersRawRefStore) for (int k = 0; k < S.Keys.Count; k++) Share(k, rawWhy);
        // (ReflectionSettable: every field while FieldInfo.SetValue is reached, until its piece narrows it)
        var reflWhy = new Why("reflection can set the field (FieldInfo.SetValue reached)");
        if (S.ReflectionSetsFields)
            for (int k = 0; k < S.Keys.Count; k++) if (S.Keys[k].Kind is KeyKind.Field or KeyKind.Static && S.Keys[k].Target is FieldDesc rf && S.ReflectionSettable(rf)) Share(k, reflWhy);
        foreach (var m in methods)
        {
            bool unheld = !bodies.ContainsKey(m) && _methods.TryGetValue(m, out var mo) && mo.StoredParams != 0;
            if (!unheld) continue;
            if (S.Summary(m) is not { } su) continue;
            var reason = new Why("written by a method whose body is not held: ", m);
            // (its raw stores, WildStores, are of numbers: a raw store of a reference is TypeSets' RawRefStore, every key)
            // (a store of a number is no reference: a Slot of a number type names no reference slot)
            // (a [RawStores] method's raw stores land where its contract says: "frame", "modeled" (its callers model them) in no
            // heap slot, "elements" in elements)
            var into = S.OwnersRawStores(m);
            foreach (var k0 in su.Stores)
            {
                var k = k0;
                if (k.Kind == KeyKind.Var || KeyType(k) is { } kt && !OwnerFacts.Counted(kt) && !IsStructType(kt)) continue;
                if (k.Kind == KeyKind.Slot && (into is "frame" or "modeled" || BodyFlow.RefSlotApi(m) != null)) continue;   // (a reference-slot API: its callers store)
                if (k.Kind == KeyKind.Slot && into == "elements" && KeyType(k) is { } et) k = MemKey.Elem(et);
                ShareStored(S.Keys.Intern(CanonKey(k)), reason);
            }
        }
        // (every key interned by now has an entry)
        while (why.Count < S.Keys.Count) why.Add(null);
        var text = new string?[why.Count];
        for (int k = 0; k < why.Count; k++) text[k] = why[k]?.ToString();
        return text;
    }

    /// <summary>Why a key is Shared, made into text only for the keys that are.</summary>
    sealed record Why(string Text, MethodDesc? M = null, FNode? Site = null)
    {
        public override string ToString() => M == null ? Text : Text + StableKey.Of(M) + (Site is not { } st ? "" : " v" + st.Id + " " + st.Op);
    }

    /// <summary>Writes: the method's own stores and its callees' writes in its roots, capped at 64 entries (past the
    /// cap, one Any entry per key: today's Mods); then every key of its Mods no entry names, as an Any entry, so that the
    /// projection on keys always holds Mods.</summary>
    IReadOnlyList<SlotRef> FinishWrites(MethodDesc m, IReadOnlyList<SlotRef> writes)
    {
        var facts = _sol.Facts(m);
        // (the keys alone first: past 64 of them the set is past the cap whatever its containers, and the answer is one
        // wild entry per key, made with no set of entries (f449: 1.7 GB of sets for methods with hundreds of Mods))
        if (writes.Count + facts.Mods.Keys.Count > 64)
        {
            var keys = new HashSet<int>();
            foreach (var w in writes) keys.Add(w.Key);
            if (facts.Mods.Wild) keys.Add(-1);
            foreach (int k in facts.Mods.Keys.Items) keys.Add(k);
            if (keys.Count > 64)
            {
                var sorted = new int[keys.Count];
                keys.CopyTo(sorted);
                Array.Sort(sorted);
                // (a view of the keys, equal key lists one array: methods past the cap mostly share their Mods, and a list of entries
                // per method was 0.85 GB live through the self-compile's lowering)
                sorted = Union(sorted);
                return new BodyFlow.WildWrites(sorted);
            }
        }
        var set = new HashSet<SlotRef>(writes);
        if (facts.Mods.Wild) set.Add(new SlotRef(AccessPath.AnyRoot, -1));
        var named = new HashSet<int>();
        foreach (var w in set) named.Add(w.Key);
        foreach (int k in facts.Mods.Keys.Items) if (!named.Contains(k)) set.Add(new SlotRef(AccessPath.AnyRoot, k));
        if (set.Count > 64)
        {
            var seen = new HashSet<int>();
            var any = new HashSet<SlotRef>();
            foreach (var w in set) if (seen.Add(w.Key)) any.Add(new SlotRef(AccessPath.AnyRoot, w.Key));
            set = any;
        }
        return Sorted(set);
    }

    /// <summary>Slots in a deterministic order (key, then the container's root, index and steps: ids are given in the
    /// solve's own deterministic order); the dump sorts by name.</summary>
    internal List<SlotRef> Sorted(IEnumerable<SlotRef> slots)
    {
        var l = new List<SlotRef>(slots);
        l.Sort(CompareSlots);
        return l;
    }

    static int CompareSlots(SlotRef a, SlotRef b)
    {
        int c = a.Key.CompareTo(b.Key);
        if (c != 0) return c;
        AccessPath x = a.Container, y = b.Container;
        if ((c = x.Root.CompareTo(y.Root)) != 0 || (c = x.Index.CompareTo(y.Index)) != 0 || (c = x.Steps.Length.CompareTo(y.Steps.Length)) != 0) return c;
        for (int i = 0; i < x.Steps.Length; i++)
            if ((c = x.Steps[i].Key.CompareTo(y.Steps[i].Key)) != 0 || (c = x.Steps[i].Elem.CompareTo(y.Steps[i].Elem)) != 0) return c;
        return 0;
    }

    // ------------------------------------------------------------------------------------------------ the alias test

    /// <summary>A path normalized for the walk: a static root becomes a step on the program's statics (root Global).</summary>
    readonly struct NPath(PathRoot root, int index, PathStep[] steps, bool global)
    {
        public readonly PathRoot Root = root; public readonly int Index = index; public readonly PathStep[] Steps = steps; public readonly bool Global = global;
    }

    static NPath Norm(AccessPath p, bool asContainerOfStatic = false)
    {
        if (p.Root == PathRoot.Static)
            return asContainerOfStatic && p.Steps.Length == 0 ? new NPath(PathRoot.Static, 0, [], true) : new NPath(PathRoot.Static, 0, [new PathStep(p.Index, false), .. p.Steps], true);
        return new NPath(p.Root, p.Index, p.Steps, false);
    }

    /// <summary>May the two paths denote the same object?</summary>
    public bool MayAlias(AccessPath a, AccessPath b, BodyOwners where)
    {
        EnsureSolved();
        if (_top) return true;
        using (Lock()) return MayAliasN(Norm(a), a.Steps.Length + (a.Root == PathRoot.Static ? 1 : 0), Norm(b), b.Steps.Length + (b.Root == PathRoot.Static ? 1 : 0), where, out _);
    }

    /// <summary>The objects at the first <paramref name="na"/> and <paramref name="nb"/> steps of two normalized paths.</summary>
    bool MayAliasN(NPath a, int na, NPath b, int nb, BodyOwners where, out ConflictReason why)
    {
        int i = na - 1, j = nb - 1;
        while (i >= 0 && j >= 0)
        {
            int ka = a.Steps[i].Key, kb = b.Steps[j].Key;
            bool ua = Unique(ka), ub = Unique(kb);
            // (an object in a slot of a Unique key is in no other heap slot: the same object is the same slot, so the keys
            // must alias and the containers be one object; two Shared keys: anything)
            if (!ua && !ub) { why = ConflictReason.SharedStep; return true; }
            if (!KeysMayAlias(ka, kb)) { why = ConflictReason.None; return false; }
            i--; j--;
        }
        if (i < 0 && j < 0) { bool r = RootsMayAlias(a, b, where); why = r ? ConflictReason.RootAlias : ConflictReason.None; return r; }
        // one side's root against the other's step: the root's object may be in a slot of that key
        var (root, key) = i < 0 ? (a, b.Steps[j].Key) : (b, a.Steps[i].Key);
        bool may = RootMayBeIn(root, key, where);
        why = may ? ConflictReason.RootAlias : ConflictReason.None;
        return may;
    }

    bool RootsMayAlias(NPath a, NPath b, BodyOwners where)
    {
        // (Any first: a write whose container is Any may be to the statics too. A callee's store to a static is such a write
        // (Method's Writes), and a static's key aliases only that static, so the key test above has already kept the pair
        // to the one static: `Holder.S.Replace(2)`, where Replace stores Holder.S, frees the receiver the caller borrowed, f564)
        if (a.Root == PathRoot.Any || b.Root == PathRoot.Any) return true;
        if (a.Global || b.Global) return a.Global && b.Global;
        if (a.Root == b.Root && a.Index == b.Index) return true;
        if (a.Root == PathRoot.Arg && b.Root == PathRoot.Arg) return true;   // (a caller may pass one object twice)
        if (where.Flow is not { } f) return true;
        if (f.SameClass(a.Root, a.Index, b.Root, b.Index)) return true;
        var pa = f.EffProv(a.Root, a.Index); var pb = f.EffProv(b.Root, b.Index);
        if (pa.Unknown || pb.Unknown) return true;
        foreach (int x in pa.Keys.Items) foreach (int y in pb.Keys.Items) if (KeysMayAlias(x, y)) return true;
        return false;
    }

    bool RootMayBeIn(NPath r, int key, BodyOwners where)
    {
        if (r.Global) return false;   // (the statics are no object)
        if (r.Root == PathRoot.Any || where.Flow is not { } f) return true;
        var p = f.EffProv(r.Root, r.Index);
        if (p.Unknown) return true;
        foreach (int x in p.Keys.Items) if (KeysMayAlias(x, key)) return true;
        return false;
    }

    /// <summary>Does a write to <paramref name="write"/> break a borrow of <paramref name="path"/>? The write
    /// conflicts at step i when its key may alias the step's key by type and its container may be the object the path
    /// reaches before that step.</summary>
    public bool Conflicts(SlotRef write, AccessPath path, BodyOwners where, out ConflictReason why)
    {
        EnsureSolved();
        if (_top) { why = ConflictReason.Top; return true; }
        using (Lock())
        {
            if (write.Wild) { why = ConflictReason.Wild; return true; }
            var c = Norm(write.Container, asContainerOfStatic: write.Container.Root == PathRoot.Static && write.Container.Index == write.Key);
            var p = Norm(path);
            for (int i = 0; i < p.Steps.Length; i++)
            {
                if (!KeysMayAlias(write.Key, p.Steps[i].Key)) continue;
                if (MayAliasN(c, c.Steps.Length, p, i, where, out var w))
                {
                    why = w == ConflictReason.RootAlias && i == 0 && c.Steps.Length == 0 ? ConflictReason.TypeAndPath : w == ConflictReason.None ? ConflictReason.TypeAndPath : w;
                    return true;
                }
            }
            why = ConflictReason.None;
            return false;
        }
    }

}

/// <summary>A body's values, for one plan (or a held body in the solve).</summary>
public sealed class BodyOwners
{
    internal static readonly BodyOwners Top = new(null, null);
    readonly OwnerFacts? _facts;
    internal readonly BodyFlow? Flow;

    internal BodyOwners(OwnerFacts? facts, BodyFlow? flow) { _facts = facts; Flow = flow; }

    /// <summary>The value's provenance at its definition, Arg atoms symbolic. Top for a value the flow does not track.</summary>
    public Prov Prov(FNode v) { if (Flow == null) return Memory.Prov.Top; using (_facts!.Lock()) return Flow.ProvOf(v); }
    public AccessPath? Path(FNode v) { if (Flow == null) return null; using (_facts!.Lock()) return Flow.PathOf(v); }

    /// <summary>The value's object is in no heap slot at <paramref name="use"/>: detached at its definition (its Arg
    /// atoms through ParamProv), and no store of it, or of a value it is joined with, may come before the use.</summary>
    public bool DetachedAt(FNode v, FNode use) { if (Flow == null || _facts == null) return false; using (_facts.Lock()) return Flow.DetachedAt(v, use); }

    /// <summary>The store that makes <paramref name="load"/> a take, or null: the same slot (same container value, same
    /// index value, or the same static) overwritten after the load in its block with nothing between that may throw, call,
    /// read or write a slot of an aliasing key. The slot's thread sharing is not asked here (R3: the consumer asks).</summary>
    public FNode? TakeOverwrite(FNode load) { if (Flow == null) return null; using (_facts!.Lock()) return Flow.TakeOverwrite(load); }

    /// <summary>The calls after <paramref name="load"/> in its block, with nothing between that may throw or touch the slot,
    /// whose callee's Takes (in the call's argument paths) clear the slot the load read (a field or a static slot: an
    /// element's index is no path).</summary>
    public IEnumerable<(FNode Call, SlotRef Slot)> CallTakes(FNode load) { if (Flow == null) return []; using (_facts!.Lock()) return new List<(FNode Call, SlotRef Slot)>(Flow.CallTakes(load)); }
}

public sealed partial class ProgramSolution
{
    /// <summary>Facts (Memory/Owners.cs): TypeSets' external parameters (null before the sets are solved: all).</summary>
    internal bool OwnersExternal(MethodDesc m) => _externalParams?.Contains(m) ?? true;
    /// <summary>A reference was stored through a raw pointer (TypeSets' RawRefStore; true when the sets are not solved).</summary>
    internal bool OwnersRawRefStore => _ts?.RawRefStore ?? true;
    /// <summary>Two keys may name one slot: the same key; two element keys or a Slot key and another, by their types
    /// (KeysMayAlias0, Unsafe.As's pairs included). Two different fields or statics never, nor a field and an element.</summary>
    internal bool OwnersKeysMayAlias(MemKey a, MemKey b)
    {
        if (a == b) return true;
        if (a.Kind is KeyKind.Var or KeyKind.Private || b.Kind is KeyKind.Var or KeyKind.Private) return false;
        bool af = a.Kind is KeyKind.Field or KeyKind.Static, bf = b.Kind is KeyKind.Field or KeyKind.Static;
        if (af && bf) return false;
        if (af && b.Kind == KeyKind.Elem || bf && a.Kind == KeyKind.Elem) return false;
        return KeysMayAlias(a, b) || KeysMayAlias(b, a);
    }
    internal static TypeDesc? OwnersArrayDataReference(MethodDesc m) => IsArrayDataReference(m);
    internal string? OwnersRawStores(MethodDesc m) => RawStoresOf(m);
}

/// <summary>A heap store the flow saw: the keys written (a struct's inner keys for a struct value), the container in
/// the body's paths, and the value stored (null: a write of no tracked value) with its provenance.</summary>
internal readonly record struct StoreEv(FNode Site, int[] Keys, AccessPath? Container, FNode? Value, Prov Prov);

/// <summary>A tracked argument passed to a parameter of the call's targets (empty: not known, an unknown store).</summary>
internal sealed record PassEv(FNode Call, MethodDesc[] Callees, int Param, FNode Arg, Prov Prov);

/// <summary>One body's values: provenance and access path per tracked value (a reference, or a struct holding
/// references), the classes of values that may be one object (phis, casts, frame variables, a call's result that is an
/// argument), the heap stores, the arguments passed, the takes, and the method's summary. Flow-insensitive over SSA,
/// iterated to its fixed point; made once per held body in the solve and once per plan for a consumer.</summary>
internal sealed class BodyFlow
{
    readonly OwnerFacts F;
    readonly ProgramSolution S;
    /// <summary>The body's local part (FlowLocal), shared by every flow of the body.</summary>
    internal readonly FlowLocal L;
    public readonly MethodDesc M;
    public readonly FBody B;
    readonly bool _held, _solving, _wide;
    readonly HashSet<int> _takesShared;
    readonly FNode?[] _byId;
    readonly Prov[] _prov;
    readonly AccessPath?[] _path;
    readonly bool[] _done;
    readonly int[] _uf;
    /// <summary>Per node: the base path its own path was made from (a step's container), so a pass makes no new path when the
    /// base is the same object. Its own Val path and a call's targets are the local part's, made once per body.</summary>
    readonly AccessPath?[] _pathBase;
    readonly AccessPath?[] _own;
    readonly MethodDesc[]?[] _targets;
    readonly bool[] _targetsDone;
    readonly int[] _pos;
    readonly Dictionary<int, List<FNode>> _varStores;
    readonly HashSet<int> _addressedVars;
    readonly Dictionary<FNode, FNode> _takes;
    readonly List<FNode> _rets;
    // (the body's writes: slots, until past Writes' cap of 64 they fall to their keys, each a wild-container entry)
    readonly HashSet<SlotRef> _writes;
    HashSet<int>? _writeKeys;
    /// <summary>The replaced flow's key set, cleared, for _writeKeys when the writes pass the cap (a cleared set adds in insertion
    /// order, as a new one).</summary>
    HashSet<int>? _spareKeys;
    HashSet<int> TakeKeySet() { var k = _spareKeys ?? []; _spareKeys = null; return k; }

    void AddWrite(AccessPath container, int key, bool own = true)
    {
        if (own && _writeLog != null) _writeLog.Add(new WriteStep(container, key, null, null));
        if (_writeKeys != null) { _writeKeys.Add(key); return; }
        if (_writes.Add(new SlotRef(container, key)) && _writes.Count > 64)
        {
            _writeKeys = TakeKeySet();
            foreach (var w in _writes) _writeKeys.Add(w.Key);
            _writes.Clear();
        }
    }
    /// <summary>The body's writes as it made them, in order (a solving flow's: OwnerFacts.Solve): its own slot written, or a call whose
    /// callees' writes it joined, with the paths its arguments had. Its Writes are a function of this log and the callees' summaries,
    /// so ReplayWrites makes them again under the callees' summaries as they are now, as a new flow of the body would.</summary>
    readonly List<WriteStep>? _writeLog;
    readonly record struct WriteStep(AccessPath? Container, int Key, MethodDesc[]? Callees, Func<int, AccessPath?>? ArgPath);
    public readonly List<StoreEv> Stores;
    public readonly List<PassEv> Passes;
    public readonly List<(int Key, FNode Site)> DoubleStores;
    public readonly List<(int Key, FNode Site)> Copies;
    /// <summary>The keys of the body's takes (the local part's).</summary>
    public List<int> TakeKeys => L.TakeKeys;
    /// <summary>Per class root: the store events of its values (a heap store, or a pass to a parameter the callee may store).</summary>
    readonly Dictionary<int, List<(FNode Site, IdSet Keys, bool Unknown)>> _events;
    readonly Dictionary<FBlock, HashSet<FBlock>> _reach;

    static readonly HashSet<int> s_none = [];

    /// <summary>The flow of a body over its local part (made once per body: FlowLocal), under the callees' summaries as they are now
    /// (<paramref name="solving"/>: a covered callee with none yet is its bottom) and these take keys taken as copies. <paramref name="recycle"/>:
    /// the flow this one replaces (the same body's, in the solve's iteration), whose per-value arrays it clears and takes over.</summary>
    public BodyFlow(FlowLocal local, bool solving, HashSet<int>? takesShared = null, bool wide = false, BodyFlow? recycle = null)
    {
        L = local; F = local.F; S = F.Solution; M = local.M; B = local.B; _held = local.Held; _solving = solving; _wide = wide;
        if (solving) _writeLog = recycle?.L == local && recycle._writeLog is { } wl ? wl : [];
        _writeLog?.Clear();
        _takesShared = takesShared ?? F.FinalTakesShared ?? s_none;
        int n = local.N;
        _byId = local.ById; _pos = local.Pos; _own = local.Own; _targets = local.Targets; _targetsDone = local.TargetsDone;
        _varStores = local.VarStores; _addressedVars = local.AddressedVars; _takes = local.Takes; _rets = local.Rets; _reach = local.Reach;
        if (recycle != null && recycle.L == local)
        {
            // (the replaced flow's arrays, cleared: the solve's iteration makes a flow per run of a method, R4)
            _prov = recycle._prov; _path = recycle._path; _done = recycle._done; _uf = recycle._uf; _pathBase = recycle._pathBase;
            Array.Clear(_prov); Array.Clear(_path); Array.Clear(_done); Array.Clear(_pathBase);
            // (and its lists and tables, cleared: their capacity kept, R4.3)
            _writes = recycle._writes; Stores = recycle.Stores; Passes = recycle.Passes; DoubleStores = recycle.DoubleStores; Copies = recycle.Copies; _events = recycle._events;
            _writes.Clear(); Stores.Clear(); Passes.Clear(); DoubleStores.Clear(); Copies.Clear(); _events.Clear();
            _spareKeys = recycle._writeKeys ?? recycle._spareKeys; _spareKeys?.Clear();
            recycle._writeKeys = null; recycle._spareKeys = null;
        }
        else
        {
            _prov = new Prov[n]; _path = new AccessPath?[n]; _done = new bool[n]; _uf = new int[n]; _pathBase = new AccessPath?[n];
            _writes = []; Stores = []; Passes = []; DoubleStores = []; Copies = []; _events = new();
        }
        for (int i = 0; i < n; i++) _uf[i] = i;
        Fix();
        Classes();
        Events();
    }

    /// <summary>Unsafe.As&lt;T&gt;(object): the same object, viewed as another class.</summary>
    static bool IsReinterpretValue(MethodDesc m, FNode n) => n.Kind == VK.Ref && n.ArgCount > 0 && n.A[0].Kind == VK.Ref && m.GetName() == "As" && MethodSummary.IsReinterpret(m);

    public static bool Tracked(FNode n) => n.Kind == VK.Ref || n.Kind == VK.Struct && n.Type != null && OwnerFacts.Counted(n.Type);

    // ---------------------------------------------------------------------------------------------- provenance and paths

    void Fix()
    {
        // (sets only grow; a path changes at most twice per phi (unset, one path, its own Val): a few passes settle it)
        for (int pass = 0; ; pass++)
        {
            bool changed = false, wide = _wide || pass >= 12;
            foreach (var b in B.Blocks)
            {
                foreach (var x in b.Phis) changed |= Step(x, wide);
                foreach (var x in b.Code) changed |= Step(x, wide);
            }
            if (!changed || pass > 40) break;
        }
    }

    bool Step(FNode x, bool wide)
    {
        bool tracked = x.HasValue && Tracked(x), addr = x.Op is Opc.LdFldA or Opc.LdSFldA or Opc.LdElemA or Opc.LocA;
        if (!tracked && !addr) return false;
        bool changed = false;
        if (tracked)
        {
            var p = Eval(x);
            var old = _prov[x.Id];
            var nw = _done[x.Id] ? old.Join(p, S.Pool) : p;
            if (!_done[x.Id] || !nw.Equals(old)) { _prov[x.Id] = nw; changed = true; }
        }
        var path = EvalPath(x, wide);
        if (!Equals(path, _path[x.Id])) { _path[x.Id] = path; changed = true; }
        _done[x.Id] = true;
        return changed;
    }

    Prov P(FNode n) => n.Id < _prov.Length && _done[n.Id] ? _prov[n.Id] : Tracked(n) ? Prov.Detached : Prov.Top;

    /// <summary>A value read out of a slot of the key: held there, or for a struct (its type as read, <paramref name="actual"/>:
    /// a field key's own type may be open) held by the slots of its inner keys.</summary>
    Prov KeyProv(int key, TypeDesc? actual)
    {
        if (OwnerFacts.IsStructType(actual)) return new Prov(S.Pool.OfSorted(F.InnerKeys(actual!)), 0, false);
        return F.KeyProv(key);
    }

    Prov KeysProv(IdSet keys, TypeDesc? actual)
    {
        if (OwnerFacts.IsStructType(actual)) return new Prov(S.Pool.OfSorted(F.InnerKeys(actual!)), 0, false);
        return new Prov(keys, 0, false);
    }

    int FieldKey(FieldDesc f) => F.FieldKey(f);
    int ElemKey(TypeDesc e) => F.ElemKey(e);

    Prov Eval(FNode n)
    {
        switch (n.Op)
        {
            case Opc.Arg: return n.I is >= 0 and < 32 ? new Prov(IdSet.Empty, 1u << (int)n.I, false) : Prov.Top;
            case Opc.LdNull: return Prov.Detached;
            case Opc.NewArr: case Opc.Box: return Prov.Detached;
            case Opc.NewObj when n.X is MethodDesc ctor:
            {
                if (!ctor.OwningType.IsValueType) return Prov.Detached;
                var r = Prov.Detached;
                foreach (var a in n.A) if (Tracked(a)) r = r.Join(P(a), S.Pool);
                return r;
            }
            case Opc.LdFld when n.X is FieldDesc f:
                if (_takes.ContainsKey(n) && !_takesShared.Contains(FieldKey(f))) return Prov.Detached;
                return KeyProv(FieldKey(f), f.FieldType);
            case Opc.LdSFld when n.X is FieldDesc sf:
                if (_takes.ContainsKey(n) && !_takesShared.Contains(FieldKey(sf))) return Prov.Detached;
                return KeyProv(FieldKey(sf), sf.FieldType);
            case Opc.LdElem when n.ArgCount > 0 && n.A[0].Type is ArrayType at:
            {
                int k = ElemKey(at.ElementType);
                if (_takes.ContainsKey(n) && !_takesShared.Contains(k)) return Prov.Detached;
                return KeyProv(k, at.ElementType);
            }
            case Opc.LdInd or Opc.LdObj when n.ArgCount > 0:
                return AddrKeys(n.A[0]) is { } ks && !ks.Frame ? KeysProv(ks.Keys, n.Type) : Prov.Top;
            case Opc.CastClass or Opc.IsInst when n.ArgCount > 0 && Tracked(n.A[0]): return P(n.A[0]);
            case Opc.UnboxAny when n.Kind == VK.Ref && n.ArgCount > 0 && Tracked(n.A[0]): return P(n.A[0]);
            case Opc.Phi: case Opc.Select:
            {
                var r = Prov.Detached;
                foreach (var a in n.A) if (Tracked(a)) r = r.Join(P(a), S.Pool);
                return r;
            }
            case Opc.VarLd:
            {
                // (an address-taken variable may hold what a callee wrote through its address, and what the body stored, the
                // parameter it started as included: f555, RuntimeFieldInfo.SetValue's value after CheckValue(ref value) is the
                // caller's object, so the key it was read from is shared by the store SetValueInternal makes)
                var r = _addressedVars.Contains((int)n.I) ? Prov.Top : Prov.Detached;
                if (_varStores.TryGetValue((int)n.I, out var l)) foreach (var a in l) if (Tracked(a)) r = r.Join(P(a), S.Pool);
                return r;
            }
            case Opc.Call when n.X is MethodDesc cm:
            {
                if (IsReinterpretValue(cm, n)) return P(n.A[0]);
                if (RefSlotApi(cm) is "exchange" && n.ArgCount > 0) return AddrKeys(n.A[0]) is { Frame: false } xk ? KeysProv(xk.Keys, n.Type) : Prov.Top;
                if (MethodSummary.NewByName(cm, n) != null) return Prov.Detached;
                var targets = Targets(n);
                if (targets == null) return Prov.Top;
                var r = Prov.Detached;
                foreach (var t in targets)
                {
                    var mo = Callee(t);
                    if (mo == null) continue;   // (a member of this component not summarized yet: its bottom)
                    var rp = mo.ResultProv;
                    r = r.Join(new Prov(rp.Keys, 0, rp.Unknown), S.Pool);
                    for (int i = 0; i < 32; i++)
                        if ((rp.Args & (1u << i)) != 0) r = r.Join(i < n.ArgCount && Tracked(n.A[i]) ? P(n.A[i]) : Prov.Top, S.Pool);
                }
                return r;
            }
        }
        return Prov.Top;
    }

    /// <summary>A callee's summary; null for a member of the component being solved that has none yet (its bottom).
    /// Top for a method outside the solution.</summary>
    MethodOwners? Callee(MethodDesc t)
    {
        if (F.Solved(t) is { } mo) return mo;
        if (_solving && S.Covers(t)) return null;
        return MethodOwners.Top;
    }

    /// <summary>The methods a call may run, every one in the solution, or null: an intrinsic, calli, a delegate, a target
    /// outside the solution (Unknown).</summary>
    MethodDesc[]? Targets(FNode n)
    {
        if (n.Id < _targetsDone.Length)
        {
            if (_targetsDone[n.Id]) return _targets[n.Id];
            _targetsDone[n.Id] = true;
            return _targets[n.Id] = Targets0(n);
        }
        return Targets0(n);
    }

    MethodDesc[]? Targets0(FNode n)
    {
        if (n.Op == Opc.CallI || n.X is not MethodDesc m) return null;
        if (n.Op == Opc.NewObj)
        {
            if (m.OwningType.IsString || m.OwningType.IsDelegate || m.OwningType is ArrayType) return null;
            return S.Covers(m) ? [m] : null;
        }
        if (!S.Covers(m) && S.LoweredInline(m)) return null;
        if (Il2Native.IL.Lower.IlCompiler.IsDelegateInvoke(m) && m.GetTypicalMethodDefinition() is Internal.TypeSystem.Ecma.EcmaMethod { IsRuntimeImplemented: true }) return null;
        IReadOnlyList<MethodDesc> ts = (CallKind)n.Sub == CallKind.Direct ? [m] : (_held ? S.CallTargetsOf(M, n.Id) : null) ?? S.CallTargets(n);
        if (ts.Count == 0) return [];
        foreach (var t in ts) if (!S.Covers(t)) return null;
        return [.. ts];
    }

    /// <summary>A call that moves an address on within the place it points into: Unsafe.Add, Subtract, AddByteOffset,
    /// SubtractByteOffset (false), the compiler's InlineArrayElementRef and InlineArrayFirstElementRef (true); else null.</summary>
    static bool? ElementStep(MethodDesc m)
    {
        if (m.OwningType is not MetadataType t) return null;
        if (t.GetName() == "Unsafe" && t.GetNamespace() == "System.Runtime.CompilerServices" && m.GetName() is "Add" or "Subtract" or "AddByteOffset" or "SubtractByteOffset" && m.Signature.Length == 2 && m.Signature[0] is ByRefType) return false;
        if (t.GetName() == "<PrivateImplementationDetails>" && m.GetName() is "InlineArrayElementRef" or "InlineArrayFirstElementRef") return true;
        return null;
    }

    internal static string? RefSlotApi(MethodDesc m) =>
        m.OwningType is MetadataType ot && ot.GetNamespace() == "System.Threading" && m.Signature.Length > 1 && m.Signature[0] is ByRefType br && OwnerFacts.Counted(br.ParameterType)
            ? ot.GetName() == "Interlocked" && m.GetName() is "Exchange" or "CompareExchange" ? "exchange" : ot.GetName() == "Volatile" && m.GetName() == "Write" ? "write" : null
            : null;

    AccessPath Base(FNode x) => x.Id < _path.Length && _path[x.Id] is { } p ? p : Own(x);

    AccessPath? EvalPath(FNode n, bool wide)
    {
        switch (n.Op)
        {
            case Opc.Arg: return n.Kind == VK.Ptr || n.Type is ByRefType ? null : Root(n, PathRoot.Arg, (int)n.I);
            case Opc.LdSFld when n.X is FieldDesc sf: return Root(n, PathRoot.Static, FieldKey(sf));
            case Opc.LdSFldA when n.X is FieldDesc af: return Root(n, PathRoot.Static, FieldKey(af));
            case Opc.LdFld or Opc.LdFldA when n.X is FieldDesc f && n.ArgCount > 0:
                return f.IsStatic ? Root(n, PathRoot.Static, FieldKey(f)) : StepPath(n, Base(n.A[0]), new PathStep(FieldKey(f), false));
            case Opc.LdElem or Opc.LdElemA when n.ArgCount > 0 && n.A[0].Type is ArrayType at:
                return StepPath(n, Base(n.A[0]), new PathStep(ElemKey(at.ElementType), true));
            case Opc.LocA: return Root(n, PathRoot.Var, (int)n.I);
            case Opc.VarLd: return Root(n, PathRoot.Var, (int)n.I);
            case Opc.LdInd or Opc.LdObj when n.ArgCount > 0: return AddrPath(n.A[0]) ?? Own(n);
            case Opc.CastClass or Opc.IsInst when n.ArgCount > 0: return Base(n.A[0]);
            case Opc.UnboxAny when n.Kind == VK.Ref && n.ArgCount > 0: return Base(n.A[0]);
            case Opc.Phi: case Opc.Select:
            {
                if (wide) return Own(n);
                AccessPath? one = null;
                foreach (var a in n.A)
                {
                    if (!Tracked(a)) continue;
                    if (a.Op == Opc.LdNull) continue;   // (null names no object)
                    if (a.Id >= _path.Length || !_done[a.Id]) continue;   // (not seen yet: the next pass)
                    var ap = Base(a);
                    if (one == null) one = ap; else if (!one.Equals(ap)) return Own(n);
                }
                return one ?? Own(n);
            }
            case Opc.Call when n.X is MethodDesc cm:
            {
                if (IsReinterpretValue(cm, n)) return Base(n.A[0]);
                var targets = Targets(n);
                if (targets is not { Length: > 0 }) return Own(n);
                AccessPath? one = null;
                foreach (var t in targets)
                {
                    var mo = Callee(t);
                    if (mo == null) continue;
                    if (mo.ResultPath is not { } rp) return Own(n);
                    var sp = rp.Substitute(i => i < n.ArgCount && n.A[i].Kind == VK.Ref ? Base(n.A[i]) : null);
                    if (one == null) one = sp; else if (!one.Equals(sp)) return Own(n);
                }
                return one == null ? Own(n) : n.Id < _path.Length && one.Equals(_path[n.Id]) ? _path[n.Id] : one;
            }
        }
        return n.HasValue && Tracked(n) ? Own(n) : null;
    }

    AccessPath Own(FNode n) => n.Id < _own.Length ? _own[n.Id] ??= new(PathRoot.Val, n.Id, []) : new(PathRoot.Val, n.Id, []);

    /// <summary>A root path, the one already there when it is the same.</summary>
    AccessPath Root(FNode n, PathRoot r, int index) => n.Id < _path.Length && _path[n.Id] is { Steps.Length: 0 } p && p.Root == r && p.Index == index ? p : new(r, index, []);

    /// <summary>The base's path one step further, the one already there when made from the same base.</summary>
    AccessPath StepPath(FNode n, AccessPath bp, PathStep s)
    {
        if (n.Id < _path.Length && ReferenceEquals(_pathBase[n.Id], bp) && _path[n.Id] is { } old) return old;
        var r = bp.Append(s);
        if (n.Id < _path.Length) _pathBase[n.Id] = bp;
        return r;
    }

    /// <summary>The path of the object an address points into the slot of (the address's own path), or null.</summary>
    AccessPath? AddrPath(FNode a)
    {
        if (a.Op is Opc.LdFldA or Opc.LdSFldA or Opc.LdElemA or Opc.LocA) return a.Id < _path.Length ? _path[a.Id] : null;
        if (a.Op == Opc.Call && a.X is MethodDesc m && m.GetName() == "As" && MethodSummary.IsReinterpret(m) && a.ArgCount > 0) return AddrPath(a.A[0]);
        return null;
    }

    /// <summary>The keys an address may name, or null when not known (a raw pointer, an address the type sets cannot
    /// place). Frame: it names the method's own frame or a caller's (no heap slot).</summary>
    (IdSet Keys, bool Frame)? AddrKeys(FNode a, int depth = 0)
    {
        if (depth > 8) return null;
        switch (a.Op)
        {
            case Opc.LdFldA when a.X is FieldDesc f:
                if (!f.IsStatic && a.ArgCount > 0 && a.A[0].Kind != VK.Ref && AddrKeys(a.A[0], depth + 1) is { Frame: true }) return (IdSet.Empty, true);
                return (S.Pool.Of(FieldKey(f)), false);
            case Opc.LdSFldA when a.X is FieldDesc sf: return (S.Pool.Of(FieldKey(sf)), false);
            case Opc.LdElemA when a.ArgCount > 0 && a.A[0].Type is ArrayType at: return (S.Pool.Of(ElemKey(at.ElementType)), false);
            case Opc.LocA: return (IdSet.Empty, true);
            case Opc.Arg when a.Type is ByRefType:
            {
                // (the type sets' answer for the parameter, interned once per body: the local part's)
                if (L.AddrKeys.TryGetValue(a.Id, out var known)) return known;
                (IdSet, bool)? r = null;
                if (_held && S.AddrParamKeys(M, (int)a.I) is { } pk)
                {
                    var ids = pk.Where(k => k.Kind != KeyKind.Var).Select(k => S.Keys.Intern(OwnerFacts.CanonKey(k))).Distinct().ToList();
                    r = (S.Pool.Of(ids), ids.Count == 0);
                }
                return L.AddrKeys[a.Id] = r;
            }
            // (MemoryMarshal.GetArrayDataReference<T>(T[]): the array's first element)
            case Opc.Call when a.X is MethodDesc dm && ProgramSolution.OwnersArrayDataReference(dm) is { } et:
                return (S.Pool.Of(ElemKey(et)), false);
            // (Unsafe.Add and its kin moved on from an address: the same frame, or the same arrays' elements (a field's address
            // moved on could be another field's); the compiler's InlineArrayElementRef, FirstElementRef: an [InlineArray]
            // struct's element, the struct's one field, or the frame it lives in)
            case Opc.Call when a.X is MethodDesc m && a.ArgCount > 0 && a.A[0].Type is ByRefType && ElementStep(m) is { } inline:
            {
                if (AddrKeys(a.A[0], depth + 1) is not { } inner) return null;
                if (inner.Frame) return inner;
                var ids = new List<int>();
                foreach (int k in inner.Keys.Items)
                {
                    var mk = S.Keys[k];
                    if (mk.Kind == KeyKind.Elem) { ids.Add(k); continue; }
                    if (!inline || mk.Kind != KeyKind.Field || mk.Target is not FieldDesc f || f.IsStatic || f.FieldType is not MetadataType { IsValueType: true, IsInlineArray: true } st) return null;
                    FieldDesc? only = null;
                    foreach (var x in st.GetFields()) { if (x.IsStatic) continue; if (only != null) return null; only = x; }
                    if (only == null) return null;
                    ids.Add(FieldKey(only));
                }
                return (S.Pool.Of(ids), false);
            }
            // (Unsafe.As, AsRef: the same place seen as another type)
            case Opc.Call when a.X is MethodDesc m && MethodSummary.IsReinterpret(m) && a.ArgCount > 0:
                return AddrKeys(a.A[0], depth + 1);
            case Opc.Call when a.X is MethodDesc rm && a.Type is ByRefType && S.Covers(rm) && (CallKind)a.Sub == CallKind.Direct:
            {
                if (L.AddrKeys.TryGetValue(a.Id, out var known)) return known;
                (IdSet, bool)? r = null;
                if (S.AddrRetKeys(rm) is { } rk)
                {
                    var ids = rk.Where(k => k.Kind != KeyKind.Var).Select(k => S.Keys.Intern(OwnerFacts.CanonKey(k))).Distinct().ToList();
                    r = (S.Pool.Of(ids), ids.Count == 0);
                }
                return L.AddrKeys[a.Id] = r;
            }
            case Opc.Phi:
            {
                var acc = IdSet.Empty; bool frame = true;
                foreach (var x in a.A)
                {
                    if (x.Op == Opc.LdNull || x.Op == Opc.Const) continue;
                    if (AddrKeys(x, depth + 1) is not { } k) return null;
                    acc = S.Pool.Join(acc, k.Keys); frame &= k.Frame;
                }
                return (acc, frame && acc.IsEmpty);
            }
        }
        return null;
    }

    // ---------------------------------------------------------------------------------------------- classes

    int Find(int x) { while (_uf[x] != x) { _uf[x] = _uf[_uf[x]]; x = _uf[x]; } return x; }
    void Union(FNode a, FNode b) { int x = Find(a.Id), y = Find(b.Id); if (x != y) { if (x < y) _uf[y] = x; else _uf[x] = y; } }
    internal int ClassOf(FNode n) => n.Id < _uf.Length ? Find(n.Id) : -1;

    void Classes()
    {
        foreach (var b in B.Blocks)
            for (int bi = -b.Phis.Count; bi < b.Code.Count; bi++)
            {
                var n = bi < 0 ? b.Phis[bi + b.Phis.Count] : b.Code[bi];
                if (!n.HasValue || !Tracked(n)) continue;
                switch (n.Op)
                {
                    case Opc.Phi: case Opc.Select: foreach (var a in n.A) if (Tracked(a)) Union(n, a); break;
                    case Opc.CastClass or Opc.IsInst or Opc.UnboxAny when n.ArgCount > 0 && Tracked(n.A[0]): Union(n, n.A[0]); break;
                    case Opc.VarLd: if (_varStores.TryGetValue((int)n.I, out var l)) foreach (var a in l) if (Tracked(a)) Union(n, a); break;
                    case Opc.NewObj when n.X is MethodDesc ctor && ctor.OwningType.IsValueType: foreach (var a in n.A) if (Tracked(a)) Union(n, a); break;
                    case Opc.Call when n.X is MethodDesc cm:
                    {
                        if (IsReinterpretValue(cm, n)) { Union(n, n.A[0]); break; }
                        if (Targets(n) is not { } ts) break;
                        foreach (var t in ts)
                            if (Callee(t) is { } mo)
                                for (int i = 0; i < 32 && i < n.ArgCount; i++)
                                    if ((mo.ResultProv.Args & (1u << i)) != 0 && Tracked(n.A[i])) Union(n, n.A[i]);
                        break;
                    }
                }
            }
    }

    /// <summary>The value at a class's definition points that make a new object (not a phi, a cast or a frame variable's
    /// read, which carry one along): the blocks a store must loop back through to see another object.</summary>
    static bool Carries(FNode n) => n.Op is Opc.Phi or Opc.Select or Opc.CastClass or Opc.IsInst or Opc.VarLd || n.Op == Opc.UnboxAny && n.Kind == VK.Ref;

    // ---------------------------------------------------------------------------------------------- stores and passes

    void Event(FNode value, FNode site, IdSet keys, bool unknown)
    {
        int c = ClassOf(value);
        if (c < 0) return;
        if (!_events.TryGetValue(c, out var l)) _events[c] = l = [];
        l.Add((site, keys, unknown));
    }

    void Store(FNode site, int[] keys, AccessPath? container, FNode? value)
    {
        if (value is { } v0 && (!Tracked(v0) || v0.Op == Opc.LdNull || Frozen(v0, 0))) value = null;
        Stores.Add(new StoreEv(site, keys, container, value, value is { } v1 ? P(v1) : Prov.Detached));
        if (value is { } v2) Event(v2, site, S.Pool.Of(keys), false);
    }

    /// <summary>2.3's frozen values: a literal, or a Persistent static's value (seen through casts), is never freed and holds
    /// nothing the program frees: storing it is no copy (its provenance stays what it is for every other question).</summary>
    bool Frozen(FNode v, int depth) => v.Op switch
    {
        Opc.LdStr => true,
        Opc.LdSFld when v.X is FieldDesc sf => S.Persistent(sf),
        Opc.CastClass or Opc.IsInst when v.ArgCount > 0 && depth < 8 => Frozen(v.A[0], depth + 1),
        _ => false,
    };

    void Write(AccessPath? container, int key) => AddWrite(container == null ? AccessPath.AnyRoot : container.InSummaryRoots(), key);

    /// <summary>The keys a store of a value of type <paramref name="actual"/> into a slot of the key writes references to.</summary>
    int[] Stored(int key, TypeDesc? actual) => OwnerFacts.IsStructType(actual) ? F.InnerKeys(actual!) : [key];

    void Events()
    {
        foreach (var b in B.Blocks)
            foreach (var n in b.Code)
            {
                switch (n.Op)
                {
                    case Opc.StFld when n.X is FieldDesc f && n.ArgCount > 1:
                    {
                        int k = FieldKey(f);
                        if (f.IsStatic) { var sc = new AccessPath(PathRoot.Static, k, []); Write(sc, k); Store(n, Stored(k, f.FieldType), sc, n.A[1]); break; }
                        var container = n.A[0].Kind == VK.Ref ? Base(n.A[0]) : AddrPath(n.A[0]);
                        if (n.A[0].Kind != VK.Ref && AddrKeys(n.A[0]) is { Frame: true }) break;   // (a struct in a frame: no heap slot)
                        Write(container, k);
                        Store(n, Stored(k, f.FieldType), container, n.A[1]);
                        break;
                    }
                    case Opc.StSFld when n.X is FieldDesc sf && n.ArgCount > 0:
                    {
                        int k = FieldKey(sf); var sc = new AccessPath(PathRoot.Static, k, []);
                        Write(sc, k); Store(n, Stored(k, sf.FieldType), sc, n.A[0]);
                        break;
                    }
                    case Opc.StElem when n.ArgCount > 2:
                    {
                        if (n.A[0].Type is ArrayType at)
                        {
                            int k = ElemKey(at.ElementType);
                            Write(Base(n.A[0]), k); Store(n, Stored(k, at.ElementType), Base(n.A[0]), n.A[2]);
                        }
                        else
                        {
                            int k = S.Keys.Intern(MemKey.Slot(n.A[2].Type ?? M.Context.GetWellKnownType(WellKnownType.Object)));
                            Write(null, k); Store(n, [k], null, n.A[2]);
                        }
                        break;
                    }
                    case Opc.StInd when n.ArgCount > 1: AddressStore(n, n.A[0], n.A[1], MethodSummary.StoredType(n)); break;
                    case Opc.InitObj when n.ArgCount > 0: AddressStore(n, n.A[0], null, n.X as TypeDesc); break;
                    case Opc.CpBlk: case Opc.InitBlk: AddWrite(AccessPath.AnyRoot, -1); break;
                    // (the returned values are the local part's, FlowLocal.Rets)
                    case Opc.NewObj when n.X is MethodDesc ctor: NewObj(n, ctor); break;
                    case Opc.Call when n.X is MethodDesc cm: Call(n, cm); break;
                    case Opc.CallI: foreach (var a in n.A) if (Tracked(a)) { Passes.Add(new PassEv(n, [], 0, a, P(a))); Event(a, n, IdSet.Empty, true); } break;
                }
            }
        DoubleStoresOf();
    }

    void AddressStore(FNode site, FNode addr, FNode? value, TypeDesc? type)
    {
        var ks = AddrKeys(addr);
        if (ks is { Frame: true }) return;
        if (ks is { } known)
        {
            var c = AddrContainer(addr);
            var keys = new List<int>();
            foreach (int k in known.Keys.Items) { Write(c, k); keys.AddRange(Stored(k, type)); }
            Store(site, [.. keys.Distinct()], c, value);
            return;
        }
        // (a raw store of a primitive, not a native int nor in the runtime's own code: the slots and elements of its width, as
        // the summaries read it (MethodSummary.AddressStore, rc-elision's port); no reference is stored)
        if (type is { IsPrimitive: true } && type.Category is not (TypeFlags.IntPtr or TypeFlags.UIntPtr) && addr.Type is not ByRefType
            && M.OwningType is MetadataType ot && !(ot.Module == ot.Context.SystemModule && ot.GetNamespace().StartsWith("Il2Native", StringComparison.Ordinal)))
        {
            foreach (var w in MethodSummary.SameWidth(type)) { var pt = type.Context.GetWellKnownType(w); Write(null, S.Keys.Intern(MemKey.Slot(pt))); Write(null, ElemKey(pt)); }
            return;
        }
        if (type == null || addr.Kind == VK.Ptr && !(addr.Type is ByRefType)) { AddWrite(AccessPath.AnyRoot, -1); if (value is { } tv && Tracked(tv)) Store(site, [], null, tv); return; }
        // (a method's [RawStores] contract, as the type sets read it: "frame" and "modeled" land in no
        // heap slot the store names (a modeled method's callers are the stores), "elements" in an array's elements)
        // (the body of a reference-slot API: its callers' calls are the stores, rule 4)
        if (RefSlotApi(M) != null) return;
        switch (S.OwnersRawStores(M))
        {
            case "frame" or "modeled": return;
            case "elements":
            {
                int ek = ElemKey(type);
                Write(null, ek);
                Store(site, OwnerFacts.Counted(type) ? [ek] : [], null, value);
                return;
            }
        }
        int sk = S.Keys.Intern(MemKey.Slot(type));
        Write(null, sk);
        Store(site, OwnerFacts.Counted(type) ? [sk] : [], null, value);
    }

    /// <summary>The container of the slot an address names, in the body's paths (null: unknown).</summary>
    AccessPath? AddrContainer(FNode a) => a.Op switch
    {
        Opc.LdFldA when a.X is FieldDesc f => f.IsStatic ? new AccessPath(PathRoot.Static, FieldKey(f), []) : a.ArgCount > 0 ? (a.A[0].Kind == VK.Ref ? Base(a.A[0]) : AddrPath(a.A[0])) : null,
        Opc.LdSFldA when a.X is FieldDesc sf => new AccessPath(PathRoot.Static, FieldKey(sf), []),
        Opc.LdElemA when a.ArgCount > 0 => Base(a.A[0]),
        Opc.Call when a.X is MethodDesc m && m.GetName() == "As" && MethodSummary.IsReinterpret(m) && a.ArgCount > 0 => AddrContainer(a.A[0]),
        _ => null,
    };

    void NewObj(FNode n, MethodDesc ctor)
    {
        var t = ctor.OwningType;
        if (t.IsDelegate)
        {
            // (lowering writes the delegate's fields: its target is stored in the delegate)
            if (n.ArgCount > 0 && Tracked(n.A[0]))
            {
                var keys = DelegateKeys(t);
                foreach (int k in keys) Write(Own(n), k);
                Store(n, keys, Own(n), n.A[0]);
            }
            return;
        }
        if (Targets(n) is not { } ts) { foreach (var a in n.A) if (Tracked(a)) { Passes.Add(new PassEv(n, [], 0, a, P(a))); Event(a, n, IdSet.Empty, true); } return; }
        // (parameter 0 is the new object, a reference type's; a struct's is the address of its temporary)
        for (int i = 0; i < n.ArgCount; i++) Pass(n, ts, i + 1, n.A[i]);
        if (!t.IsValueType) Pass(n, ts, 0, n);
        CalleeWrites(n, ts, i => i == 0 ? (t.IsValueType ? null : Own(n)) : i - 1 < n.ArgCount && n.A[i - 1].Kind == VK.Ref ? Base(n.A[i - 1]) : null);
    }

    int[] DelegateKeys(TypeDesc t)
    {
        var l = new List<int>();
        for (var x = t; x != null; x = x.BaseType)
            if (x is DefType dt)
                foreach (var f in dt.GetFields())
                    if (!f.IsStatic && f.FieldType.Category is TypeFlags.Class or TypeFlags.Interface) l.Add(FieldKey(f));
        return [.. l.Distinct().OrderBy(x => x)];
    }

    void Pass(FNode call, MethodDesc[] callees, int param, FNode arg)
    {
        if (!Tracked(arg) || arg.Op == Opc.LdNull) return;
        Passes.Add(new PassEv(call, callees, param, arg, P(arg)));
        bool stored = false, unknown = false; var keys = IdSet.Empty;
        foreach (var t in callees)
        {
            var mo = Callee(t);
            if (mo == null) continue; // (the stored parameters are no writes: a callee's Writes joined whole leave them, c230)
            if (param < 32 && (mo.StoredParams & (1u << param)) != 0) { stored = true; unknown |= (mo.StoresUnknown & (1u << param)) != 0; if (param < mo.ParamKeys.Length) keys = S.Pool.Join(keys, mo.ParamKeys[param]); }
            else if (param >= 32) { stored = true; unknown = true; }
        }
        if (stored) Event(arg, call, keys, unknown);
    }

    // (the callees' Writes past the cap, each joined whole: Summarize unions their keys once, where adding each key at each call
    // made the owners' solve most of the self-compile's memory solve)
    // (each array once, by reference: the solve's wild keys are interned by content, OwnerFacts.Union, so equal ones are one array)
    List<int[]>? _calleeWild;

    /// <summary>A callee's Writes joined whole when they are past the cap and so are (or will be, with them) the body's: the same
    /// keys AddWrite would add one by one, and over 64 of them, so the body's writes fall to their keys too.</summary>
    bool JoinedWild(MethodOwners mo)
    {
        if (mo._finish != null || mo.WildKeys is not { } wk || _writeKeys == null && wk.Length <= 64) return false;
        if (_writeKeys == null)
        {
            _writeKeys = TakeKeySet();
            foreach (var w in _writes) _writeKeys.Add(w.Key);
            _writes.Clear();
        }
        var cw = _calleeWild ??= [];
        bool had = false;
        foreach (var x in cw) if (ReferenceEquals(x, wk)) { had = true; break; }
        if (!had) cw.Add(wk);
        return true;
    }

    void CalleeWrites(FNode call, MethodDesc[] callees, Func<int, AccessPath?> argPath)
    {
        _writeLog?.Add(new WriteStep(null, 0, callees, argPath));
        JoinCalleeWrites(callees, argPath);
    }

    void JoinCalleeWrites(MethodDesc[] callees, Func<int, AccessPath?> argPath)
    {
        foreach (var t in callees)
            if (Callee(t) is { } mo && !JoinedWild(mo))
            {
                // (by index, not the list's boxed enumerator)
                var ws = mo.Writes;
                for (int i = 0; i < ws.Count; i++)
                {
                    var w = ws[i];
                    if (_writeKeys != null) { _writeKeys.Add(w.Key); continue; }
                    AddWrite(w.Container.Root == PathRoot.Any && w.Container.Steps.Length == 0 ? AccessPath.AnyRoot : w.Container.Substitute(argPath).InSummaryRoots(), w.Key, own: false);
                }
            }
    }

    void Call(FNode n, MethodDesc cm)
    {
        if (cm.OwningType is MetadataType ot)
        {
            string ns = ot.GetNamespace(), name = ot.GetName(), mn = cm.GetName();
            // (the reference-slot APIs: a store of a reference through the address, 2.3 rule 4)
            if (RefSlotApi(cm) != null && n.ArgCount > 1)
            {
                AddressStore(n, n.A[0], n.A[1], ((ByRefType)cm.Signature[0]).ParameterType);
                return;
            }
            // (a block copy of references between live arrays, rule 3: Array.Copy, Buffer.Memmove of references, Rt.MoveRefs;
            // the runtime's moves, Rt.MoveRange and MoveRotated, move)
            if (ns == "System" && name == "Array" && mn is "Copy" or "ConstrainedCopy" && cm.Signature.IsStatic)
            {
                foreach (var a in n.A) if (a.Type is ArrayType at && OwnerFacts.Counted(at.ElementType)) foreach (int k in Stored(ElemKey(at.ElementType), at.ElementType)) Copies.Add((k, n));
                if (n.A.Any(a => a.Kind == VK.Ref && a.Type is not ArrayType)) Copies.Add((-2, n));   // (an Array: any element key)
            }
            else if (ns == "System" && name == "Buffer" && mn == "Memmove" && cm.HasInstantiation && OwnerFacts.Counted(cm.Instantiation[0]) && !InsideMemmove())
            {
                for (int ai = 0; ai < n.ArgCount && ai < 2; ai++)
                {
                    var a = n.A[ai];
                    if (AddrKeys(a) is { } ks) { if (!ks.Frame) foreach (int k in ks.Keys.Items) foreach (int sk in Stored(k, cm.Instantiation[0])) Copies.Add((sk, n)); }
                    else Copies.Add((S.Keys.Intern(MemKey.Slot(cm.Instantiation[0])), n));
                }
            }
            else if (ns == "Il2Native.Runtime" && name == "Rt" && mn == "MoveRefs" && !InsideMemmove()) Copies.Add((-2, n));
        }
        // (a call of a method whose raw store is "modeled" (Il2NativeArrays.SetBoxed: Array.SetValue): a store of its value into
        // an element of the array, of each array type the type sets say it can be; any element when they do not know)
        if (n.ArgCount == 3 && S.OwnersRawStores(cm) == "modeled" && Tracked(n.A[2]))
        {
            var keys = new List<int>();
            var exact = _held ? S.ExactTypes(M, n.A[0]) : null;
            if (exact == null) keys.Add(ElemKey(M.Context.GetWellKnownType(WellKnownType.Object)));
            else foreach (var t in exact) if (t is ArrayType at && OwnerFacts.Counted(at.ElementType)) keys.AddRange(Stored(ElemKey(at.ElementType), at.ElementType));
            foreach (int k in keys) Write(Base(n.A[0]), k);
            Store(n, [.. keys.Distinct()], Base(n.A[0]), n.A[2]);
        }
        var ts = Targets(n);
        if (ts == null)
        {
            // (an intrinsic that writes no program key keeps nothing; any other unknown call may keep what it is given)
            bool keeps = !(S.LoweredInline(cm) && !S.Covers(cm) && IntrinsicSignatures.Of(cm).Writes is IntrinsicWrites.None or IntrinsicWrites.Chars or IntrinsicWrites.TypeTable or IntrinsicWrites.NoReferences or IntrinsicWrites.RefSlot);
            if (keeps) foreach (var a in n.A) if (Tracked(a) && a.Op != Opc.LdNull) { Passes.Add(new PassEv(n, [], 0, a, P(a))); Event(a, n, IdSet.Empty, true); }
            return;
        }
        for (int i = 0; i < n.ArgCount; i++) Pass(n, ts, i, n.A[i]);
        CalleeWrites(n, ts, i => i < n.ArgCount && n.A[i].Kind == VK.Ref ? Base(n.A[i]) : null);
    }

    bool InsideMemmove() => M.GetName() == "Memmove" && M.OwningType is MetadataType mo && mo.GetName() == "Buffer" && mo.GetNamespace() == "System";

    /// <summary>2.3 rule 2: a class of values stored twice (two events), or once at a site that may run again for the same
    /// object (a loop back to the store that does not pass through a definition making a new one).</summary>
    void DoubleStoresOf()
    {
        var classes = new List<int>(_events.Keys);
        classes.Sort();
        foreach (int c in classes)
        {
            var evs = _events[c];
            bool twice = evs.Count >= 2 || evs.Count == 1 && MayRepeat(c, evs[0].Site);
            if (!twice) continue;
            foreach (var (site, keys, _) in evs) foreach (int k in keys.Items) DoubleStores.Add((k, site));
        }
    }

    Dictionary<int, List<FNode>>? _origins;

    bool MayRepeat(int cls, FNode site)
    {
        if (_origins == null)
        {
            _origins = new();
            foreach (var b in B.Blocks)
                for (int bi = -b.Phis.Count; bi < b.Code.Count; bi++)
                {
                    var x = bi < 0 ? b.Phis[bi + b.Phis.Count] : b.Code[bi];
                    if (!x.HasValue || !Tracked(x) || Carries(x)) continue;
                    int c = ClassOf(x);
                    if (!_origins.TryGetValue(c, out var l)) _origins[c] = l = [];
                    l.Add(x);
                }
        }
        var defs = new HashSet<FBlock>();
        bool before = false;
        if (_origins.TryGetValue(cls, out var os))
            foreach (var x in os)
            {
                defs.Add(x.Block);
                if (x.Block == site.Block && _pos[x.Id] < _pos[site.Id]) before = true;
            }
        if (defs.Contains(site.Block) && before) return false;
        var seen = new HashSet<FBlock>();
        var work = new Stack<FBlock>();
        foreach (var s in Succs(site.Block)) work.Push(s);
        while (work.Count > 0)
        {
            var b = work.Pop();
            if (b == site.Block) return true;
            if (defs.Contains(b) || !seen.Add(b)) continue;
            foreach (var s in Succs(b)) work.Push(s);
        }
        return false;
    }

    static IEnumerable<FBlock> Succs(FBlock b) => b.Succs.Concat(Ownership.ExceptionSuccs(b));

    bool Reaches(FBlock from, FBlock to)
    {
        if (!_reach.TryGetValue(from, out var set))
        {
            set = [];
            var work = new Stack<FBlock>();
            foreach (var s in Succs(from)) work.Push(s);
            while (work.Count > 0) { var b = work.Pop(); if (set.Add(b)) foreach (var s in Succs(b)) work.Push(s); }
            _reach[from] = set;
        }
        return set.Contains(to);
    }

    // ---------------------------------------------------------------------------------------------- takes

    /// <summary>The body's takes (FlowLocal's, once per body): each slot load with its overwrite.</summary>
    internal static void FindTakes(OwnerFacts F, FBody body, Dictionary<FNode, FNode> takes, List<int> takeKeys)
    {
        foreach (var b in body.Blocks)
            foreach (var l in b.Code)
            {
                if (!IsSlotLoad(l)) continue;
                if (Window(F, l) is { } s) { takes[l] = s; takeKeys.Add(LoadKey(F, l)); }
            }
    }

    int LoadKey(FNode l) => LoadKey(F, l);
    static int LoadKey(OwnerFacts F, FNode l) => l.Op == Opc.LdElem ? F.ElemKey(((ArrayType)l.A[0].Type!).ElementType) : F.FieldKey((FieldDesc)l.X!);

    /// <summary>A counted load of a slot: a static (no literal, no RVA data), a field of an object, an element of a reference array.</summary>
    static bool IsSlotLoad(FNode n) => n.Kind == VK.Ref && n.Op switch
    {
        Opc.LdSFld => n.X is FieldDesc f && !f.IsLiteral && !f.HasRva,
        Opc.LdFld => n.ArgCount == 1 && n.A[0].Kind == VK.Ref && n.X is FieldDesc,
        Opc.LdElem => n.ArgCount == 2 && n.A[0].Type is ArrayType,
        _ => false,
    };

    /// <summary>The store writes the slot the load read: the same static, the same field of the same container value, the
    /// same element (array value and index value).</summary>
    static bool SameSlot(FNode load, FNode store) => load.Op switch
    {
        Opc.LdSFld => store.Op == Opc.StSFld && store.X == load.X && store.ArgCount == 1,
        Opc.LdFld => store.Op == Opc.StFld && store.X == load.X && store.ArgCount == 2 && store.A[0] == load.A[0],
        Opc.LdElem => store.Op == Opc.StElem && store.ArgCount == 3 && store.A[0] == load.A[0] && SameValue(store.A[1], load.A[1]) && store.A[2].Kind == VK.Ref,
        _ => false,
    };

    /// <summary>Two index values are equal: the same node, equal constants, or a field read that gives what the last store of
    /// that field of the same object in its block put there (`_items[--_size]` then `_items[_size] = null`).</summary>
    static bool SameValue(FNode a, FNode b) =>
        a == b || a.Op == Opc.Const && b.Op == Opc.Const && a.Kind == b.Kind && a.I == b.I || Forwarded(b) == a || Forwarded(a) == b;

    static FNode? Forwarded(FNode b)
    {
        if (b.Op != Opc.LdFld || b.Kind == VK.Ref || b.Kind == VK.Struct || b.Volatile || b.ArgCount != 1 || b.Block.IsNull) return null;
        var code = b.Block.Code;
        for (int k = code.IndexOf(b) - 1; k >= 0; k--)
        {
            var n = code[k];
            if (n.Op == Opc.StFld && n.X == b.X) return n.A[0] == b.A[0] ? n.A[1] : null;
            if (n.Op is Opc.Call or Opc.CallI or Opc.NewObj or Opc.StInd or Opc.CpBlk or Opc.InitBlk || n.Op == Opc.InitObj && n.A[0].Op != Opc.LocA || n.Op == Opc.LdFldA && n.X == b.X) return null;
        }
        return null;
    }

    /// <summary>The value stored is null: a null, or a variable's read whose last write before it in the window is an InitObj
    /// of the variable's address (`default(T)` of a reference T).</summary>
    static bool KnownNull(FNode v, List<FNode> before)
    {
        if (v.Op == Opc.LdNull || v.Op == Opc.Const && v.Kind == VK.Ref && v.I == 0) return true;
        if (v.Op != Opc.VarLd) return false;
        for (int k = before.Count - 1; k >= 0; k--)
        {
            var n = before[k];
            if (n.Op == Opc.InitObj && n.A[0].Op == Opc.LocA && n.A[0].I == v.I) return true;
            if (n.Op is Opc.VarSt or Opc.LocA && n.I == v.I) { if (n.Op == Opc.LocA && k + 1 < before.Count && before[k + 1].Op == Opc.InitObj && before[k + 1].A[0] == n) continue; return false; }
        }
        return false;
    }

    /// <summary>The operations after the load in program order along its straight line: the rest of its block, then, while the
    /// block ends in an unconditional branch to a block it alone enters (same try region, no phi), that block.</summary>
    static IEnumerable<FNode> After(FNode load)
    {
        var b = load.Block;
        int k = b.Code.IndexOf(load) + 1;
        for (int guard = 0; guard < 16; guard++)
        {
            for (; k < b.Code.Count; k++) yield return b.Code[k];
            if (b.Code.Count == 0 || b.Succs.Count != 1 || b.Code[^1].Op != Opc.Br) yield break;
            var s = b.Succs[0];
            if (s.Preds.Count != 1 || s.Phis.Count > 0 || s.Region != b.Region || s == load.Block) yield break;
            b = s; k = 0;
        }
    }

    /// <summary>The operation may read the slot's key (a load or an address of the same static, field, or a reference element).</summary>
    static bool ReadsKey(FNode load, FNode n) => load.Op switch
    {
        Opc.LdSFld => n.Op is Opc.LdSFld or Opc.LdSFldA && n.X == load.X,
        Opc.LdFld => n.Op is Opc.LdFld or Opc.LdFldA && n.X == load.X,
        Opc.LdElem => n.Op is Opc.LdElem or Opc.LdElemA && (n.Kind == VK.Ref || n.Op == Opc.LdElemA),
        _ => true,
    };

    /// <summary>The operation may write the slot's key directly (a store of the same static or field, any reference element
    /// store for an element key, any store through an address).</summary>
    static bool WritesKey(FNode load, FNode n) => n.Op switch
    {
        Opc.StSFld => load.Op == Opc.LdSFld && n.X == load.X,
        Opc.StFld => load.Op == Opc.LdFld && n.X == load.X,
        Opc.StElem => load.Op == Opc.LdElem && n.ArgCount == 3 && n.A[2].Kind is VK.Ref or VK.Struct,
        Opc.InitObj => n.ArgCount == 0 || n.A[0].Op != Opc.LocA,
        Opc.StInd or Opc.CpBlk or Opc.InitBlk => true,
        _ => false,
    };

    /// <summary>The operation cannot raise an exception and runs no code of the program's.</summary>
    static bool CannotThrow(FNode n) => n.Op switch
    {
        Opc.Const or Opc.Arg or Opc.Phi or Opc.Select or Opc.Cmp or Opc.Un or Opc.LdNull or Opc.LdStr or Opc.LdToken or Opc.VarLd
            or Opc.LocA or Opc.SizeOf or Opc.Retain or Opc.LdFtn or Opc.Br or Opc.BrIf or Opc.Switch or Opc.Unreachable => true,
        Opc.InitObj => n.ArgCount == 1 && n.A[0].Op == Opc.LocA,
        Opc.Bin => !(n.Ovf || (BinOp)n.Sub is BinOp.Div or BinOp.DivUn or BinOp.Rem or BinOp.RemUn && n.Kind is VK.I32 or VK.I64),
        Opc.Conv => !n.Ovf,
        Opc.VarSt => n.ArgCount > 0 && n.A[0].Kind != VK.Ref,
        _ => false,
    };

    /// <summary>2.4's take (amended: the window rule of Moves.cs): the first store of the load's
    /// slot on its straight line, when every operation strictly between cannot throw (or is a store of the load into an object
    /// made in this body, or a read of a field of an object already dereferenced), none reads or writes the slot's key, the
    /// loaded value is not counted or released there, and the overwrite cannot throw (an element overwrite stores null).
    /// Null: no take.</summary>
    static FNode? Window(OwnerFacts F, FNode load)
    {
        var before = new List<FNode>();
        var deref = new HashSet<FNode>();
        foreach (var n in load.Block.Code)
        {
            if (n.Op is Opc.LdFld or Opc.StFld or Opc.LdFldA or Opc.LdElem or Opc.StElem or Opc.LdLen && n.ArgCount > 0) deref.Add(n.A[0]);
            if (n == load) break;
        }
        foreach (var n in After(load))
        {
            if (SameSlot(load, n))
            {
                if (n.A[^1] == load) return null;
                if (n.Op == Opc.StElem && !KnownNull(n.A[2], before)) return null;
                return n;
            }
            before.Add(n);
            if (!WindowOp(F, load, n, deref)) return null;
        }
        return null;
    }

    static bool WindowOp(OwnerFacts F, FNode load, FNode n, HashSet<FNode> deref)
    {
        if (n.Op is Opc.Retain or Opc.Release) return n.Op == Opc.Retain && !(n.ArgCount > 0 && n.A[0] == load);
        if (ReadsKey(load, n) || WritesKey(load, n)) return false;
        if (CannotThrow(n) && n.A.IndexOf(load) < 0) return true;
        // (a store of the load into an object made here, at a field that is not the slot's key)
        if (n.Op == Opc.StFld && n.ArgCount == 2 && n.A[1] == load && n.A[0].Op == Opc.NewObj && n.X is FieldDesc f && !f.IsStatic && !F.KeysMayAlias(F.FieldKey(f), LoadKey(F, load))) return true;
        // (a field read of the loaded value: its null check fails only when the take moved no object)
        if (n.Op == Opc.LdFld && n.ArgCount == 1 && n.A[0] == load && n.Kind != VK.Struct) { deref.Add(load); return true; }
        // (a number read from a field of an object already dereferenced: no check can fail, no count is taken)
        if (n.Op == Opc.LdFld && n.Kind is not (VK.Ref or VK.Struct) && n.ArgCount == 1 && n.A[0] != load && (deref.Contains(n.A[0]) || n.A[0].Op == Opc.NewObj)) return true;
        return false;
    }

    internal FNode? TakeOverwrite(FNode load) => _takes.GetOrNull(load);

    /// <summary>The node is one of this body's (the flow saw it).</summary>
    internal bool Holds(FNode n) => n.Id < _byId.Length && _byId[n.Id] == n;

    /// <summary>A node's index in its block's code (-1 for a phi); a node the flow did not see (made later): searched.</summary>
    int Pos(FNode n) => n.Id < _pos.Length && _byId[n.Id] == n ? _pos[n.Id] : n.Block.Code.IndexOf(n);

    internal IEnumerable<(FNode Call, SlotRef Slot)> CallTakes(FNode load)
    {
        if (load.Op is not (Opc.LdFld or Opc.LdSFld) || load.Kind != VK.Ref) yield break;
        var b = load.Block;
        int i = Pos(load);
        if (i < 0) yield break;
        int key = LoadKey(load);
        var mine = load.Op == Opc.LdSFld ? new AccessPath(PathRoot.Static, key, []) : load.A[0].Kind == VK.Ref ? Base(load.A[0]) : AddrPath(load.A[0]);
        if (mine == null) yield break;
        var deref = new HashSet<FNode>();
        for (int j = 0; j <= i; j++) if (b.Code[j].Op is Opc.LdFld or Opc.StFld or Opc.LdFldA or Opc.LdElem or Opc.StElem or Opc.LdLen && b.Code[j].ArgCount > 0) deref.Add(b.Code[j].A[0]);
        for (int j = i + 1; j < b.Code.Count; j++)
        {
            var s = b.Code[j];
            if (s.Op == Opc.Call && (CallKind)s.Sub == CallKind.Direct && s.X is MethodDesc m && F.Solved(m) is { } mo)
            {
                foreach (var t in mo.Takes)
                    if (t.Key == key && t.Container.Substitute(x => x < s.ArgCount && s.A[x].Kind == VK.Ref ? Base(s.A[x]) : null).Equals(mine))
                        yield return (s, new SlotRef(mine, key));
                yield break;
            }
            if (!WindowOp(F, load, s, deref)) yield break;
        }
    }

    // ---------------------------------------------------------------------------------------------- queries

    internal Prov ProvOf(FNode v) => v.Id < _prov.Length && _done[v.Id] && Tracked(v) ? _prov[v.Id] : Prov.Top;
    internal AccessPath? PathOf(FNode v) => v.Id < _path.Length && _done[v.Id] ? _path[v.Id] : null;

    Prov[]? ParamProv => F.Solved(M)?.ParamProv;

    internal bool DetachedAt(FNode v, FNode use)
    {
        if (v.Id >= _prov.Length || !_done[v.Id] || !Tracked(v)) return false;
        if (!F.Resolve(_prov[v.Id], ParamProv).IsDetached) return false;
        if (!_events.TryGetValue(ClassOf(v), out var evs)) return true;
        foreach (var (site, _, _) in evs)
        {
            if (site == use) continue;
            if (site.Block == use.Block ? Pos(site) < Pos(use) || Reaches(site.Block, site.Block) : Reaches(site.Block, use.Block)) return false;
        }
        return true;
    }

    FNode? RootNode(PathRoot r, int index) => r switch
    {
        PathRoot.Val => index < _byId.Length ? _byId[index] : null,
        PathRoot.Arg => B.Args.FirstOrNull(a => !a.IsNull && a.I == index),
        PathRoot.Var => _varStores.TryGetValue(index, out var l) ? l.FirstOrNull(Tracked) : null,
        _ => null,
    };

    internal bool SameClass(PathRoot ra, int ia, PathRoot rb, int ib)
    {
        var a = RootNode(ra, ia); var b = RootNode(rb, ib);
        return a is { } x && b is { } y && ClassOf(x) == ClassOf(y);
    }

    /// <summary>A root's provenance with what the body stores it under: its resolved Prov, the keys of its class's stores,
    /// Unknown for a store the solve cannot name (2.2 rule 3's "Prov overlap", made sound against later stores).</summary>
    internal Prov EffProv(PathRoot r, int index)
    {
        if (r == PathRoot.Var && _addressedVars.Contains(index)) return Prov.Top;
        Prov p;
        FNode? n;
        if (r == PathRoot.Var)
        {
            p = Prov.Detached; n = null;
            if (_varStores.TryGetValue(index, out var l)) foreach (var a in l) if (Tracked(a)) { p = p.Join(EffProv(PathRoot.Val, a.Id), S.Pool); }
            return p;
        }
        n = RootNode(r, index);
        if (n is not { } rn) return r == PathRoot.Arg && ParamProv is { } pp && index < pp.Length ? pp[index] : Prov.Top;
        p = F.Resolve(ProvOf(rn), ParamProv);
        if (_events.TryGetValue(ClassOf(rn), out var evs))
            foreach (var (_, keys, unknown) in evs) p = p.Join(new Prov(keys, 0, unknown), S.Pool);
        return p;
    }

    // ---------------------------------------------------------------------------------------------- the summary

    /// <summary>A returned value is fresh and its slots hold only fresh or frozen values (5.7's IsFreshResult): an array or a box
    /// made here, or the result of a direct call whose result is isolated, that nothing in this body stores into or passes on.</summary>
    bool Isolated(FNode r)
    {
        if (r.Op == Opc.LdNull) return true;
        bool fresh = r.Op is Opc.NewArr or Opc.Box
            || r.Op == Opc.Call && (CallKind)r.Sub == CallKind.Direct && r.X is MethodDesc cm && F.Solved(cm) is { ResultIsolated: true };
        if (!fresh) return false;
        int c = ClassOf(r);
        foreach (var st in Stores) if (st.Container is { Root: PathRoot.Val } p && RootNode(PathRoot.Val, p.Index) is { } root && ClassOf(root) == c) return false;
        foreach (var pe in Passes) if (ClassOf(pe.Arg) == c) return false;
        return true;
    }

    // (equal unions as one array, so a caller's set of callee arrays holds each once and the longest is more often the union)
    internal sealed class KeysComparer : IEqualityComparer<int[]>
    {
        public bool Equals(int[]? x, int[]? y) => x.AsSpan().SequenceEqual(y);
        public int GetHashCode(int[] k) { var h = new HashCode(); h.Add(k.Length); for (int i = 0; i < k.Length; i += 1 + k.Length / 64) h.Add(k[i]); return h.ToHashCode(); }
    }

    /// <summary>Writes past the cap as a view of their keys, sorted: one wild-container entry per key.</summary>
    internal sealed class WildWrites(int[] keys) : IReadOnlyList<SlotRef>
    {
        public SlotRef this[int index] => new(AccessPath.AnyRoot, keys[index]);
        public int Count => keys.Length;
        public IEnumerator<SlotRef> GetEnumerator() { foreach (int k in keys) yield return new SlotRef(AccessPath.AnyRoot, k); }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>The summary's Writes, capped (FinishWrites adds what Mods has beyond them once the solve is done).</summary>
    void WritesInto(MethodOwners mo)
    {
        if (_writeKeys != null && _calleeWild is { Count: > 0 })
        {
            // (the keys in order: Sorted's order for entries that differ only by key; the union of the callees' arrays memoized by
            // their pairs, OwnerFacts.WildUnion, interned)
            var keys = F.WildUnion(_writeKeys, _calleeWild);
            mo.Writes = new WildWrites(keys);
            mo.WildKeys = keys;
        }
        else if (_writeKeys != null)
        {
            var anyWrites = new List<SlotRef>(_writeKeys.Count);
            foreach (int k in _writeKeys) anyWrites.Add(new SlotRef(AccessPath.AnyRoot, k));
            mo.Writes = F.Sorted(anyWrites);
            var keys = new int[_writeKeys.Count];
            _writeKeys.CopyTo(keys);
            Array.Sort(keys);
            // (interned: a caller's union reads the callees' arrays by reference, OwnerFacts.WildUnion)
            mo.WildKeys = F.Union(keys);
        }
        else mo.Writes = F.Sorted(_writes);
    }

    /// <summary>The body's Writes made again from its write log under the callees' summaries as they are now (the same steps in the same
    /// order: what a new flow of the body would write, its paths being the same); into <paramref name="mo"/>. A solving flow's only.</summary>
    internal void ReplayWrites(MethodOwners mo)
    {
        _writes.Clear();
        if (_writeKeys != null) { _spareKeys = _writeKeys; _spareKeys.Clear(); _writeKeys = null; }
        _calleeWild = null;
        foreach (var w in _writeLog!)
        {
            if (w.Callees == null) AddWrite(w.Container!, w.Key, own: false);
            else JoinCalleeWrites(w.Callees, w.ArgPath!);
        }
        mo.WildKeys = null;
        WritesInto(mo);
    }

    internal MethodOwners Summarize()
    {
        int np = M.Signature.Length + (M.Signature.IsStatic ? 0 : 1);
        var mo = new MethodOwners { ParamKeys = new IdSet[np] };
        for (int i = 0; i < np; i++) mo.ParamKeys[i] = IdSet.Empty;
        // the result: what the returned values may be, with what the body stored them under
        var rp = Prov.Detached;
        AccessPath? path = null; bool pathNone = false;
        foreach (var r in _rets)
        {
            rp = rp.Join(ProvOf(r), S.Pool);
            if (_events.TryGetValue(ClassOf(r), out var evs)) foreach (var (_, keys, unknown) in evs) rp = rp.Join(new Prov(keys, 0, unknown), S.Pool);
            if (r.Op == Opc.LdNull) continue;
            var p = PathOf(r);
            if (p == null || p.Root is not (PathRoot.Arg or PathRoot.Static)) pathNone = true;
            else if (path == null) path = p;
            else if (!path.Equals(p)) pathNone = true;
        }
        mo.ResultProv = rp;
        mo.ResultPath = pathNone ? null : path;
        mo.ResultIsolated = rp.IsDetached && _rets.Count > 0 && _rets.All(Isolated);
        // the stored parameters: a parameter's class with a store event
        foreach (var a in B.Args)
        {
            if (a.IsNull || a.I is < 0 or >= 32 || a.I >= np || !Tracked(a)) continue;
            int i = (int)a.I;
            if (!_events.TryGetValue(ClassOf(a), out var evs)) continue;
            mo.StoredParams |= 1u << i;
            foreach (var (_, keys, unknown) in evs) { mo.ParamKeys[i] = S.Pool.Join(mo.ParamKeys[i], keys); if (unknown) mo.StoresUnknown |= 1u << i; }
        }
        WritesInto(mo);
        // takes: a take of a field or static slot of the method's roots whose value it returns
        var takes = new HashSet<SlotRef>();
        var retClasses = new HashSet<int>();
        foreach (var x in _rets) retClasses.Add(ClassOf(x));
        foreach (var (l, _) in _takes)
        {
            if (l.Op == Opc.LdElem || !retClasses.Contains(ClassOf(l))) continue;
            int key = LoadKey(l);
            if (_takesShared.Contains(key)) continue;
            var c = l.Op == Opc.LdSFld ? new AccessPath(PathRoot.Static, key, []) : l.A[0].Kind == VK.Ref ? Base(l.A[0]) : AddrPath(l.A[0]);
            if (c == null || c.Root is not (PathRoot.Arg or PathRoot.Static)) continue;
            takes.Add(new SlotRef(c, key));
        }
        mo.Takes = F.Sorted(takes);
        return mo;
    }
}

/// <summary>The local part of a body's flow (docs/MIDDLE-END-PLAN.md ME-B.3): what BodyFlow reads of the body alone and of the frozen
/// solve before the owners (the keys, the type sets' call targets and address keys), made once per body and shared by every flow of it:
/// the solve's runs of its component, the take passes, the queries after the solve (HeldFlow) and a plan of the same body. What varies
/// between flows (the callees' summaries, the take keys taken as copies, the widening) is read by the flow when it is made.
/// <para>Its node index, the frame variables' stores and the variables whose address is taken, the returned values and the takes (each
/// slot load with its overwrite: the window rule) are made at once, in that order, before the first flow's propagation: the keys the
/// takes intern get the ids they got when each flow found them itself. A node's own path, a call's targets and the blocks a block
/// reaches are filled on first use, as each flow filled them.</para></summary>
internal sealed class FlowLocal
{
    internal readonly OwnerFacts F;
    public readonly MethodDesc M;
    public readonly FBody B;
    /// <summary>The body is the one the solve holds (the type sets' per-site facts are its node ids').</summary>
    public readonly bool Held;
    public readonly int N;
    public readonly FNode?[] ById;
    public readonly int[] Pos;
    public readonly AccessPath?[] Own;
    public readonly MethodDesc[]?[] Targets;
    public readonly bool[] TargetsDone;
    public readonly Dictionary<int, List<FNode>> VarStores = new();
    public readonly HashSet<int> AddressedVars = new();
    public readonly Dictionary<FNode, FNode> Takes = new();
    public readonly List<int> TakeKeys = [];
    public readonly List<FNode> Rets = [];
    public readonly Dictionary<FBlock, HashSet<FBlock>> Reach = new();
    /// <summary>Per node: the keys a by-ref parameter or a direct call's by-ref result names (the type sets' answer, interned), filled on
    /// first use.</summary>
    public readonly Dictionary<int, (IdSet Keys, bool Frame)?> AddrKeys = new();

    /// <summary>The local part;<paramref name="takes"/> false: all but the takes (they intern keys, in the solution's tables, which are
    /// not thread-safe), which <see cref="FindTakes"/> adds after: the part that reads the body alone is made on all cores.</summary>
    public FlowLocal(OwnerFacts f, MethodDesc m, FBody body, bool held, bool takes = true)
    {
        F = f; M = m; B = body; Held = held;
        _version = body.Version; _values = body.ValueCount; _blocks = body.Blocks.Count;
        int n = body.ValueCount;
        foreach (var b in body.Blocks) { foreach (var x in b.Phis) n = Math.Max(n, x.Id + 1); foreach (var x in b.Code) n = Math.Max(n, x.Id + 1); }
        N = n;
        ById = new FNode?[n]; Pos = new int[n]; Own = new AccessPath?[n]; Targets = new MethodDesc[]?[n]; TargetsDone = new bool[n];
        foreach (var b in body.Blocks)
        {
            foreach (var x in b.Phis) { ById[x.Id] = x; Pos[x.Id] = -1; }
            for (int i = 0; i < b.Code.Count; i++)
            {
                var x = b.Code[i];
                ById[x.Id] = x; Pos[x.Id] = i;
                if (x.Op == Opc.VarSt && x.ArgCount > 0) { if (!VarStores.TryGetValue((int)x.I, out var l)) VarStores[(int)x.I] = l = []; l.Add(x.A[0]); }
                else if (x.Op == Opc.LocA) AddressedVars.Add((int)x.I);
                else if (x.Op == Opc.Ret && x.ArgCount > 0 && BodyFlow.Tracked(x.A[0])) Rets.Add(x.A[0]);
            }
        }
        if (takes) FindTakes();
    }

    /// <summary>The takes (the window rule), once.</summary>
    public void FindTakes() => BodyFlow.FindTakes(F, B, Takes, TakeKeys);

    // (the body's version, node count and block count when this part was made: Body.Version)
    readonly int _version, _values, _blocks;

    /// <summary>The body is as it was when this part was made: no pass changed it since (each bumps Body.Version when it changes
    /// anything; a new node advances its NextId). A part of it made again now would be this one.</summary>
    public bool Current => B.Version == _version && B.ValueCount == _values && B.Blocks.Count == _blocks;
}
