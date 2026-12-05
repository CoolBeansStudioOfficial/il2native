#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

// Shift 2's ownership, uniqueness and acyclicity inference (docs/design/SHIFT-2.md sections 2 and 3.1).
//
// THIS IS THE STUB the design lead pushed so pieces 2-4 can code against the frozen API from the start: every query
// answers Top (every key Shared, every provenance Unknown, no access paths, every write a possible conflict), and
// IsTop is true, so a consumer that checks IsTop keeps today's behaviour and the modules stay byte-identical to main.
// Piece 1 (shift-2-core) replaces the bodies, not the signatures; a signature changes only by an answer in
// docs/design/SHIFT-2.md.
//
// Switches: IL2WASM_NO_OWNERS=1 (Top, as this stub), IL2WASM_OWNERS_BREAK=1 (every key Unique: the negative tests),
// IL2WASM_OWNERS_DUMP=file, IL2WASM_OWNERS_TRACE=1.

/// <summary>A may-set of the places an object may be held by a heap slot (2.1): <c>Key(k)</c> atoms, <c>Arg(i)</c> atoms
/// (bit i: whatever the caller passed for parameter i) and Unknown. Empty: detached (fresh, or taken out of its slot).</summary>
public readonly record struct Prov(IdSet Keys, uint Args, bool Unknown)
{
    public static readonly Prov Detached = new(IdSet.Empty, 0, false);
    public static readonly Prov Top = new(IdSet.Empty, 0, true);
    public bool IsDetached => Keys.IsEmpty && Args == 0 && !Unknown;
    public Prov Join(Prov o, SetPool pool) => new(pool.Join(Keys, o.Keys), Args | o.Args, Unknown | o.Unknown);
    public override string ToString() => IsDetached ? "detached" : (Unknown ? "?" : "") + (Keys.IsEmpty ? "" : Keys.ToString()) + (Args == 0 ? "" : $" args:{Args:x}");
}

/// <summary>An access path's root (2.1). Any: an unknown prefix (a path longer than <see cref="AccessPath.MaxSteps"/>, or a
/// callee's root the caller cannot name).</summary>
public enum PathRoot : byte { Arg, Val, Static, Var, Any }

/// <summary>An access path: a root and its last <see cref="MaxSteps"/> steps (2.1). Immutable; compared by value.</summary>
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
    }

    public AccessPath Append(PathStep s) => new(Root, Index, [.. Steps, s]);

    /// <summary>A callee's path in the caller's terms: an Arg(i) root replaced by the caller's path for argument i (null:
    /// the caller cannot name it, root Any).</summary>
    public AccessPath Substitute(Func<int, AccessPath?> argPath)
    {
        if (Root != PathRoot.Arg) return Root is PathRoot.Val or PathRoot.Var ? new(PathRoot.Any, 0, Steps) : this;
        var p = argPath(Index);
        return p == null ? new(PathRoot.Any, 0, Steps) : new(p.Root, p.Index, [.. p.Steps, .. Steps]);
    }

    public bool Equals(AccessPath? o) => o != null && Root == o.Root && Index == o.Index && Steps.AsSpan().SequenceEqual(o.Steps);
    public override bool Equals(object? o) => Equals(o as AccessPath);
    public override int GetHashCode()
    {
        var h = new HashCode(); h.Add(Root); h.Add(Index);
        foreach (var s in Steps) h.Add(s);
        return h.ToHashCode();
    }
    public override string ToString() => (Root == PathRoot.Any ? "*" : Root + "(" + Index + ")") + string.Concat(Steps.Select(s => (s.Elem ? "[" : ".") + s.Key + (s.Elem ? "]" : "")));
}

/// <summary>A slot: a container as an access path and a key id (-1: every key, a wild write).</summary>
public readonly record struct SlotRef(AccessPath Container, int Key)
{
    public bool Wild => Key < 0;
}

/// <summary>What a key's slots are (2.1): counted owning references, a part's back reference, or frozen (init-only or
/// persistent).</summary>
public enum KeyEdge : byte { Owning, Back, Frozen }

/// <summary>Why a write may break a borrowed path (Borrows' statistics).</summary>
public enum ConflictReason : byte { None, TypeAndPath, SharedStep, RootAlias, Wild, Finalizer, Thread, Top }

/// <summary>A method's ownership summary (2.1), closed over its callees. Arg(i) atoms and roots stay symbolic: a caller
/// substitutes its own arguments.</summary>
public sealed class MethodOwners
{
    public static readonly MethodOwners Top = new() { ResultProv = Prov.Top, Writes = [new SlotRef(new AccessPath(PathRoot.Any, 0, []), -1)] };
    public Prov[] ParamProv = [];
    public Prov ResultProv = Prov.Top;
    public AccessPath? ResultPath;
    /// <summary>The result is fresh and its reachable slots hold only fresh or frozen values (Groups' isolated value;
    /// shift 3's IsFreshResult, SHIFT-2.md 5.7).</summary>
    public bool ResultIsolated;
    /// <summary>Sorted, at most 64 entries; past the cap one wild entry per key (today's Mods).</summary>
    public IReadOnlyList<SlotRef> Writes = [];
    /// <summary>The slots the method leaves cleared after reading them (2.4).</summary>
    public IReadOnlyList<SlotRef> Takes = [];
}

/// <summary>A body's values (2.1, 2.4), for one plan.</summary>
public sealed class BodyOwners
{
    internal static readonly BodyOwners Top = new();
    public Prov Prov(Node v) => Memory.Prov.Top;
    public AccessPath? Path(Node v) => null;
    public bool DetachedAt(Node v, Node use) => false;
    /// <summary>The store that makes <paramref name="load"/> a take (2.4), or null.</summary>
    public Node? TakeOverwrite(Node load) => null;
    public IEnumerable<(Node Call, SlotRef Slot)> CallTakes(Node load) => [];
}

/// <summary>The program's ownership facts (docs/design/SHIFT-2.md 2, 3.1), solved once per round on first use.</summary>
public sealed class OwnerFacts
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2WASM_NO_OWNERS") == "1";
    public static readonly bool Break = Environment.GetEnvironmentVariable("IL2WASM_OWNERS_BREAK") == "1";

    static readonly ConditionalWeakTable<ProgramSolution, OwnerFacts> s_of = new();
    readonly ProgramSolution _sol;

    OwnerFacts(ProgramSolution sol) { _sol = sol; }

    public static OwnerFacts Of(ProgramSolution sol) => s_of.GetValue(sol, s => new OwnerFacts(s));

    /// <summary>True while every answer is the top (the stub, IL2WASM_NO_OWNERS=1, an unsolved round): a consumer keeps
    /// its old rule.</summary>
    public bool IsTop => true;

    public bool Unique(int key) => false;
    public KeyEdge Edge(int key) => KeyEdge.Owning;
    public MethodOwners Method(MethodDesc m) => MethodOwners.Top;
    public BodyOwners Body(PlanContext ctx) => BodyOwners.Top;

    /// <summary>The take shape for any key, shared or not, from the whole-program solve without a plan (SHIFT-2.md 5.7,
    /// shift 3's IOwnershipFacts.TakeAt forwards here): the same answer as BodyOwners.TakeOverwrite.</summary>
    public Node? TakeOverwrite(MethodDesc m, Node load) => null;
    public IEnumerable<(Node Call, SlotRef Slot)> CallTakes(MethodDesc m, Node load) => [];

    /// <summary>May the two paths denote the same object (2.2)?</summary>
    public bool MayAlias(AccessPath a, AccessPath b, BodyOwners where) => true;

    /// <summary>Does a write to <paramref name="write"/> break a borrow of <paramref name="path"/> (2.2)?</summary>
    public bool Conflicts(SlotRef write, AccessPath path, BodyOwners where, out ConflictReason why)
    {
        why = ConflictReason.Top;
        return true;
    }

    public string Dump(MethodDesc? m = null) => "owners: top (stub)";

    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2WASM_OWNERS_TRACE") == "1";

    /// <summary>The prototype's report (Solver.Solve calls it): IL2WASM_OWNERS_TRACE=1 only.</summary>
    internal static void TraceSolve(ProgramSolution sol)
    {
        if (!s_trace) return;
        var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var text = new UniqueProto(sol).Run();
        Console.Error.Write(text);
        Console.Error.WriteLine($"owners(proto): {System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0} ms");
    }
}

/// <summary>PROTOTYPE (design lead, docs/design/SHIFT-2.md 2.3): the per-key Unique/Shared solve with interprocedural
/// argument and result provenance, run only for its report (IL2WASM_OWNERS_TRACE=1, from Solver.Solve). Nothing reads its
/// answer yet; piece 1 grows it into OwnerFacts. Known gaps, each a TODO of piece 1: struct values with references are not
/// followed (their stores are skipped), address stores (StInd) and block copies (Array.Copy, Memmove) only counted, takes
/// not recognized (a take stored elsewhere is a copy here: conservative), VarLd joins every store of its slot.</summary>
sealed class UniqueProto
{
    readonly ProgramSolution _sol;
    readonly SetPool _pool;
    readonly Dictionary<MethodDesc, Prov[]> _params = new();
    readonly Dictionary<MethodDesc, Prov> _results = new();
    readonly Dictionary<int, string> _shared = new();
    readonly HashSet<int> _seen = [];
    readonly HashSet<MethodDesc> _called = [];
    int _unplaced, _copies;
    bool _changed;

    public UniqueProto(ProgramSolution sol) { _sol = sol; _pool = sol.Pool; }

    static bool IsRef(Node n) => n.Kind == VK.Ref;

    Prov[] ParamsOf(MethodDesc m)
    {
        if (!_params.TryGetValue(m, out var a))
        {
            a = new Prov[m.Signature.Length + (m.Signature.IsStatic ? 0 : 1)];
            Array.Fill(a, Prov.Detached);
            _params[m] = a;
        }
        return a;
    }

    void JoinParam(MethodDesc m, int i, Prov p)
    {
        var a = ParamsOf(m);
        if (i >= a.Length) return;
        var j = a[i].Join(p, _pool);
        if (!j.Equals(a[i])) { a[i] = j; _changed = true; }
    }

    void Share(int key, string why)
    {
        if (_shared.TryAdd(key, why)) _changed = true;
    }

    public string Run()
    {
        var methods = _sol.Methods.Items.ToArray();
        // (methods called from code the solve does not see: function pointers, finalizers, exports, the entry; any method
        // no planned site calls is decided after the first pass)
        for (int pass = 0; pass < 50; pass++)
        {
            _changed = false;
            foreach (var m in methods)
                if (_sol.HeldBody(m) is { } body) Scan(m, body);
            if (pass == 0)
                foreach (var m in methods)
                    if (!_called.Contains(m) || m.IsFinalizer || m.IsVirtual)
                    {
                        var a = ParamsOf(m);
                        for (int i = 0; i < a.Length; i++) a[i] = a[i].Join(Prov.Top, _pool);
                        _changed = true;
                    }
            if (!_changed) break;
        }
        var sb = new System.Text.StringBuilder();
        int uniq = _seen.Count(k => !_shared.ContainsKey(k));
        sb.AppendLine($"owners(proto): {_seen.Count} counted keys stored, {uniq} Unique ({(_seen.Count == 0 ? 0 : 100.0 * uniq / _seen.Count):F1}%), {_shared.Count} Shared; {_unplaced} address stores and {_copies} block copies not placed (prototype)");
        foreach (var k in _seen.OrderBy(k => _sol.Keys[k].ToString(), StringComparer.Ordinal))
            sb.AppendLine("owners(proto):   " + (_shared.TryGetValue(k, out var w) ? "Shared  " + _sol.Keys[k] + "   <- " + w : "Unique  " + _sol.Keys[k]));
        return sb.ToString();
    }

    void Scan(MethodDesc m, Body body)
    {
        var memo = new Dictionary<Node, Prov>();
        var varStores = new Dictionary<int, List<Node>>();
        foreach (var b in body.Blocks) foreach (var n in b.Code) if (n.Op == Opc.VarSt && n.A.Length > 0) { if (!varStores.TryGetValue((int)n.I, out var l)) varStores[(int)n.I] = l = []; l.Add(n.A[0]); }
        var inProgress = new HashSet<Node>();
        Prov Of(Node n)
        {
            if (memo.TryGetValue(n, out var p)) return p;
            if (!inProgress.Add(n)) return Prov.Detached; // (a phi cycle: the other inputs decide; the outer pass repeats)
            p = Compute(n);
            inProgress.Remove(n);
            memo[n] = p;
            return p;
        }
        Prov Compute(Node n)
        {
            switch (n.Op)
            {
                case Opc.LdNull: case Opc.LdStr: case Opc.Const: case Opc.TypeOf: case Opc.LdToken:
                case Opc.NewObj: case Opc.NewArr: case Opc.Box: case Opc.LdFtn: case Opc.LdVirtFtn:
                    return Prov.Detached;
                case Opc.LdFld when n.X is FieldDesc f:
                    return new Prov(_pool.Of([_sol.Keys.Intern(f.IsStatic ? MemKey.Static(f) : MemKey.Field(f))]), 0, false);
                case Opc.LdSFld when n.X is FieldDesc sf:
                    return new Prov(_pool.Of([_sol.Keys.Intern(MemKey.Static(sf))]), 0, false);
                case Opc.LdElem when n.A.Length > 0 && n.A[0].Type is ArrayType at:
                    return new Prov(_pool.Of([_sol.Keys.Intern(MemKey.Elem(at.ElementType))]), 0, false);
                case Opc.CastClass: case Opc.IsInst:
                    return n.A.Length > 0 ? Of(n.A[0]) : Prov.Top;
                case Opc.Phi:
                {
                    var p = Prov.Detached;
                    foreach (var a in n.A) p = p.Join(Of(a), _pool);
                    return p;
                }
                case Opc.VarLd:
                {
                    var p = Prov.Detached;
                    if (varStores.TryGetValue((int)n.I, out var l)) foreach (var v in l) p = p.Join(Of(v), _pool);
                    return p;
                }
                case Opc.Arg:
                    return n.I < 32 ? new Prov(IdSet.Empty, 1u << (int)n.I, false) : Prov.Top;
                case Opc.Call when n.X is MethodDesc cm:
                {
                    if (n.A.Length == 1 && cm.GetName() == "As" && cm.OwningType is MetadataType ut && ut.GetName() == "Unsafe") return Of(n.A[0]);
                    var p = Prov.Detached;
                    var targets = _sol.CallTargets(n);
                    if (targets.Count == 0) return Prov.Top;
                    foreach (var t in targets)
                    {
                        if (!_sol.Covers(t) || _sol.HeldBody(t) == null) return Prov.Top;
                        var r = _results.GetValueOrDefault(t, Prov.Detached);
                        p = p.Join(new Prov(r.Keys, 0, r.Unknown), _pool);
                        for (int i = 0; i < 32 && i < n.A.Length; i++) if ((r.Args & (1u << i)) != 0) p = p.Join(Of(n.A[i]), _pool);
                    }
                    return p;
                }
                default:
                    return Prov.Top;
            }
        }
        // (an Arg atom of this method: what its callers pass)
        Prov Resolve(Prov p)
        {
            if (p.Args == 0) return p;
            var r = new Prov(p.Keys, 0, p.Unknown);
            var a = ParamsOf(m);
            for (int i = 0; i < 32 && i < a.Length; i++) if ((p.Args & (1u << i)) != 0) r = r.Join(a[i], _pool);
            return r;
        }
        var storedAt = new Dictionary<Node, int>();
        void Store(Node site, int key, Node v)
        {
            _seen.Add(key);
            if (v.Op is Opc.LdNull or Opc.LdStr) return;
            var p = Resolve(Of(v));
            if (p.Unknown) Share(key, "a value of unknown origin stored in " + m + " (" + v.Op + ")");
            foreach (int k in p.Keys.Items)
            {
                Share(key, "a copy of " + _sol.Keys[k] + " stored in " + m);
                Share(k, "copied into " + _sol.Keys[key] + " in " + m);
            }
            var root = v;
            while (root.Op is Opc.CastClass or Opc.IsInst && root.A.Length > 0) root = root.A[0];
            if (storedAt.TryGetValue(root, out var other)) { Share(key, "one value stored twice in " + m); Share(other, "one value stored twice in " + m); }
            else storedAt[root] = key;
        }
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                switch (n.Op)
                {
                    case Opc.StFld when n.X is FieldDesc f && n.A.Length > 1 && IsRef(n.A[1]):
                        Store(n, _sol.Keys.Intern(f.IsStatic ? MemKey.Static(f) : MemKey.Field(f)), n.A[1]);
                        break;
                    case Opc.StSFld when n.X is FieldDesc sf && n.A.Length > 0 && IsRef(n.A[^1]):
                        Store(n, _sol.Keys.Intern(MemKey.Static(sf)), n.A[^1]);
                        break;
                    case Opc.StElem when n.A.Length > 2 && n.A[0].Type is ArrayType at && IsRef(n.A[2]):
                        Store(n, _sol.Keys.Intern(MemKey.Elem(at.ElementType)), n.A[2]);
                        break;
                    case Opc.StInd when n.A.Length > 1 && IsRef(n.A[1]):
                        _unplaced++;
                        break;
                    case Opc.Ret when n.A.Length > 0 && IsRef(n.A[0]):
                    {
                        var r = _results.GetValueOrDefault(m, Prov.Detached);
                        var j = r.Join(Of(n.A[0]), _pool);
                        if (!j.Equals(r)) { _results[m] = j; _changed = true; }
                        break;
                    }
                    case Opc.Call or Opc.NewObj when n.X is MethodDesc cm:
                    {
                        string name = cm.GetName();
                        if (name is "Copy" or "Memmove" or "MoveRefs" or "ConstrainedCopy") _copies++;
                        var targets = n.Op == Opc.NewObj ? [cm] : _sol.CallTargets(n);
                        int shift = n.Op == Opc.NewObj ? 1 : 0; // (a constructor's this is the new object: detached)
                        foreach (var t in targets)
                        {
                            _called.Add(t);
                            for (int i = 0; i < n.A.Length; i++)
                                if (IsRef(n.A[i])) JoinParam(t, i + shift, Resolve(Of(n.A[i])));
                        }
                        break;
                    }
                }
            }
    }
}
