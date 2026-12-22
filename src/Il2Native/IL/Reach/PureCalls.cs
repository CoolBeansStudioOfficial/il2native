#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Reach;

/// <summary>Calls evaluated at compile time (NetWasm's ConstantCallEvaluator, on the IR): a static method whose
/// arguments are all constants, and whose code, under those constants, provably does nothing observable and cannot
/// throw, is replaced by its value (or removed, for a void one). The proof is the constant propagation of the callee
/// with its arguments bound: every node that can run is integer arithmetic that cannot trap (a division or a checked
/// operation only when its operands fold it in range), a comparison, a conversion between integers, a phi, a branch, or
/// a call that is itself such a call; the blocks that can run have no cycle (so it ends); every return that can run
/// gives the same constant. No field, no memory, no allocation, no exception region, no static constructor it could
/// start (a type with a .cctor and no beforefieldinit runs it at a static call), no intrinsic (whose IL is not what
/// runs) and no P/Invoke. IL2NATIVE_NO_PURE_CALLS=1: none.</summary>
public sealed class PureCalls
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_PURE_CALLS") == "1";
    const int MaxDepth = 8, MaxIL = 512;
    readonly Substitutions _subs;
    // (shared by the threads that import at once: an answer or a body is the same whoever makes it first)
    System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, Body?> _bodies = new();
    System.Collections.Concurrent.ConcurrentDictionary<(MethodDesc, ArgsKey), (bool, Val)> _memo = new();
    internal int MemoCount => _memo.Count;
    internal int BodyCount => _bodies.Count;

    /// <summary>The bodies and answers of another round's evaluator are this one's too: an answer is a function of the
    /// call alone (nothing of a round's facts is read), so the rounds of one compilation keep one memo.</summary>
    public void ShareWith(PureCalls other) { if (Environment.GetEnvironmentVariable("IL2NATIVE_NO_SHARED_PURE") == "1") return; _bodies = other._bodies; _memo = other._memo; }
    /// <summary>The evaluations in progress (a call back into one of them: not pure).</summary>
    public static int MemoHits, LocalHits, Runs, TaintedRuns;
    /// <summary>The evaluation under way met the depth bound or a call into an evaluation in progress above it: its
    /// result depends on where it was asked from, so it is kept only for the rest of the outermost evaluation
    /// (_local, cleared when it ends), never in _memo (answers must not depend on the order methods are
    /// imported in). An untainted result is what the call evaluated at depth 0 gives; a tainted one is a function of
    /// the outermost call it was made for.</summary>
    // (the evaluation under way is the thread's own: _active, _depth, _tainted and _local are per thread)
    sealed class EvalState { public readonly HashSet<(MethodDesc, ArgsKey)> Active = []; public int Depth; public bool Tainted; public readonly Dictionary<(MethodDesc, ArgsKey), (bool, Val)> Local = new(); }
    readonly System.Threading.ThreadLocal<EvalState> _state = new(() => new EvalState());

    readonly ResourceStrings _resources;
    public PureCalls(Substitutions subs, ResourceStrings? resources = null)
    {
        _subs = subs;
        _resources = resources ?? new ResourceStrings(subs);
    }

    static readonly bool s_noGenericsFold = Environment.GetEnvironmentVariable("IL2NATIVE_NO_GENERICS_FOLD") == "1";
    /// <summary>IL2NATIVE_GENERICS_FOLD_BREAK=1 (test switch, the rule broken): Generics.IsNullable&lt;T&gt;() is folded as
    /// whether T is a value type, not lowering's answer.</summary>
    static readonly bool s_genericsFoldBreak = Environment.GetEnvironmentVariable("IL2NATIVE_GENERICS_FOLD_BREAK") == "1";
    /// <summary>IL2NATIVE_PURE_CALLS_BREAK=1 (test switch, the rule broken): a call in the callee that is not itself pure
    /// is allowed, so a call with an effect is evaluated away.</summary>
    static readonly bool s_pureCallsBreak = Environment.GetEnvironmentVariable("IL2NATIVE_PURE_CALLS_BREAK") == "1";

    /// <summary>Generics.IsNullable&lt;T&gt;(), IsEnum&lt;T&gt;(), Implements&lt;T&gt;("Name`1") as lowering computes them
    /// (IlCompiler.cs's intrinsic cases: the type argument's IsNullable, IsEnum, and CanCastTo of the named generic
    /// definition over it), or null when it is not one of them or lowering would not get a value (no literal, no such
    /// definition).</summary>
    public static long? GenericsTest(MethodDesc m, Node call)
    {
        if (!m.HasInstantiation || m.OwningType is not MetadataType g || g.GetName() != "Generics" || g.GetNamespace() != "Il2Native.Runtime") return null;
        var t = m.Instantiation[0];
        if (t.IsCanonicalSubtype(CanonicalFormKind.Universal)) return null; // (T is known at run time only; lowering asks its descriptor)
        switch (m.GetName())
        {
            case "IsNullable" when call.A.Length == 0: return (s_genericsFoldBreak ? t.IsValueType : t.IsNullable) ? 1 : 0;
            case "IsEnum" when call.A.Length == 0: return t.IsEnum ? 1 : 0;
            case "Implements" when call.A.Length == 1 && call.A[0].Op == Opc.LdStr && call.A[0].X is string name && name.LastIndexOf('.') is > 0 and var dot:
                if (m.Context.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes(name[..dot]), System.Text.Encoding.UTF8.GetBytes(name[(dot + 1)..]), throwIfNotFound: false) is not MetadataType gi) return null;
                try { return t.CanCastTo(gi.MakeInstantiatedType(t)) ? 1 : 0; } catch (Exception) { return null; }
        }
        return null;
    }

    /// <summary>(pure, value): the value is Bottom for a void method.</summary>
    /// <summary>valueOnly: the call stays (an instance method's, whose receiver the call checks), only its value is
    /// wanted; its arguments may be unknown, and the body must still not depend on them for its value.</summary>
    public (bool Pure, Val Value) Evaluate(MethodDesc m, Val[] args, bool valueOnly = false)
    {
        if (Off) return (false, Val.Bottom);
        if (!valueOnly && !m.Signature.IsStatic) return (false, Val.Bottom);
        // (a callee Run refuses whatever the arguments: no key, no memo, no evaluation. Its answer does not depend on where it is
        // asked from, so an evaluation above it is not tainted by it either. IL2NATIVE_NO_PURE_ENTRY_CHECK=1: as before)
        if (!s_noEntryCheck && _impure.GetOrAdd(m, ImpureForAnyArgs)) return (false, Val.Bottom);
        var key = (m, new ArgsKey(args));
        if (_memo.TryGetValue(key, out var r)) { System.Threading.Interlocked.Increment(ref MemoHits); return r; }
        var st = _state.Value!;
        if (st.Local.TryGetValue(key, out r)) { System.Threading.Interlocked.Increment(ref LocalHits); st.Tainted = true; return r; }
        System.Threading.Interlocked.Increment(ref Runs);
        // (a recursive call while this one is evaluated, or one too deep: not pure, here)
        if (st.Depth >= MaxDepth || st.Active.Contains(key)) { st.Tainted = true; return (false, Val.Bottom); }
        bool outer = st.Tainted;
        st.Tainted = false;
        // (the key is kept from here on: its own copy of the arguments, which the caller may reuse)
        key = (m, key.Item2.Copy());
        st.Active.Add(key);
        st.Depth++;
        try { r = Run(m, args); }
        finally { st.Depth--; st.Active.Remove(key); }
        bool mine = st.Tainted;
        st.Tainted = outer | mine;
        if (mine) { System.Threading.Interlocked.Increment(ref TaintedRuns); st.Local[key] = r; }
        else _memo[key] = r;
        if (st.Depth == 0) { st.Local.Clear(); st.Tainted = false; }
        return r;
    }

    /// <summary>The arguments as the memo's key: two keys are the same when each argument shows the same (Val.ToString's
    /// text: a constant's number, a range's ends, a Type object's type, a literal's text, a typed reference's state and
    /// type, else its state), compared field by field rather than by the joined text, which a key made per
    /// evaluation (hundreds of thousands in one compile) spent most of its time and allocations on.
    /// IL2NATIVE_NO_PURE_ARG_KEYS=1: the joined text, as before.</summary>
    internal readonly struct ArgsKey : IEquatable<ArgsKey>
    {
        static readonly bool s_text = Environment.GetEnvironmentVariable("IL2NATIVE_NO_PURE_ARG_KEYS") == "1";
        readonly Val[] _a;
        readonly string? _text;
        readonly int _hash;
        public ArgsKey(Val[] a)
        {
            _a = a;
            if (s_text) { _text = string.Join(",", a.Select(x => x.ToString())); _hash = _text.GetHashCode(); return; }
            _text = null;
            var h = new HashCode();
            h.Add(a.Length);
            foreach (var v in a) h.Add(Hash(v));
            _hash = h.ToHashCode();
        }
        ArgsKey(Val[] a, string? text, int hash) { _a = a; _text = text; _hash = hash; }
        public ArgsKey Copy() => new((Val[])_a.Clone(), _text, _hash);

        // (what the text shows of a value: 0 a constant, 1 a range, 2 a Type object, 3 a literal, 4 a typed reference, 5 its state)
        static int Kind(Val v) => v.State == Val.S.Const ? 0 : v.State == Val.S.Range ? 1 : v.Obj is TypeDesc ? 2 : v.Obj is string ? 3 : v.Type != null ? 4 : 5;
        static int Hash(Val v) => Kind(v) switch
        {
            0 => HashCode.Combine(0, v.V),
            1 => HashCode.Combine(1, v.V, v.Hi),
            2 => HashCode.Combine(2, System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(v.Obj!)),
            3 => HashCode.Combine(3, ((string)v.Obj!).GetHashCode()),
            4 => HashCode.Combine(4, v.State, System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(v.Type!)),
            _ => HashCode.Combine(5, v.State),
        };
        static bool Same(Val x, Val y)
        {
            int k = Kind(x);
            if (k != Kind(y)) return false;
            return k switch
            {
                0 => x.V == y.V,
                1 => x.V == y.V && x.Hi == y.Hi,
                2 => ReferenceEquals(x.Obj, y.Obj) || x.Obj!.ToString() == y.Obj!.ToString(),
                3 => (string)x.Obj! == (string)y.Obj!,
                4 => x.State == y.State && (ReferenceEquals(x.Type, y.Type) || x.Type!.ToString() == y.Type!.ToString()),
                _ => x.State == y.State,
            };
        }
        public bool Equals(ArgsKey o)
        {
            if (_hash != o._hash) return false;
            if (_text != null || o._text != null) return _text == o._text;
            if (_a.Length != o._a.Length) return false;
            for (int i = 0; i < _a.Length; i++) if (!Same(_a[i], o._a[i])) return false;
            return true;
        }
        public override bool Equals(object? o) => o is ArgsKey k && Equals(k);
        public override int GetHashCode() => _hash;
    }

    Body? BodyOf(MethodDesc m)
    {
        if (_bodies.TryGetValue(m, out var b)) return b;
        b = null;
        if (m.GetTypicalMethodDefinition() is EcmaMethod em && !em.IsPInvoke && !em.IsInternalCall && !em.IsAbstract && !em.IsSynchronized
            && !em.HasCustomAttribute("Il2Native.Runtime", "IntrinsicAttribute") && !em.HasCustomAttribute("System.Runtime.CompilerServices", "IntrinsicAttribute") && !Il2Native.IL.Lower.IlCompiler.IsUpstreamIntrinsic(m)
            && !(m.Signature.IsStatic && m.OwningType is MetadataType { HasStaticConstructor: true, IsBeforeFieldInit: false }))
        {
            MethodIL? il = EcmaMethodIL.Create(em);
            if (il != null && il.GetILBytes().Length <= MaxIL && il.GetExceptionRegions().Length == 0)
            {
                if (m != em) il = new InstantiatedMethodIL(m, il);
                try { b = Importer.Import(m, il, resources: _resources, intrinsics: _subs.IntrinsicInputs); }
                catch (Exception e) when (e is NotSupportedException or InvalidProgramException or TypeSystemException) { b = null; }
            }
        }
        _bodies[m] = b;
        return b;
    }

    (bool, Val) Run(MethodDesc m, Val[] args)
    {
        if (m.Signature.IsStatic && m.OwningType is MetadataType { HasStaticConstructor: true, IsBeforeFieldInit: false }) return (false, Val.Bottom);
        if (_subs.Method(m) is { } stub) return (true, stub.HasValue ? Val.Of(stub.Value) : Val.Bottom);
        var body = BodyOf(m);
        if (body == null || body.Regions.Count != 1 || body.Vars.Count != 0 || body.UsesLocAlloc) return (false, Val.Bottom);
        // (a node no constants make allowed, in a block that runs whatever the arguments: the answer below is "not pure" for
        // every call, so the propagation (and the evaluations of the calls it meets) is not run. IL2NATIVE_NO_PURE_ENTRY_CHECK=1: it is)
        if (!s_noEntryCheck && _entryForbidden.GetOrAdd(body, EntryForbidden)) return (false, Val.Bottom);
        var s = Sccp.Solve(body, new Bound(this, args));
        var ret = Val.Top;
        bool anyRet = false;
        foreach (var b in s.ExecutableBlocks)
            foreach (var n in b.Code)
            {
                if (!Allowed(n, s)) return (false, Val.Bottom);
                if (n.Op == Opc.Ret) { anyRet = true; if (n.A.Length > 0) ret = Val.Meet(ret, s.Operand(n, 0)); }
            }
        if (!anyRet || HasCycle(body, s)) return (false, Val.Bottom);
        if (m.Signature.ReturnType.IsVoid) return (true, Val.Bottom);
        return ret.IsConst ? (true, ret) : (false, Val.Bottom);
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, bool> _impure = new();

    /// <summary>Evaluate answers "not pure" for m whatever the arguments.</summary>
    static readonly bool s_noLazyArgs = Environment.GetEnvironmentVariable("IL2NATIVE_NO_LAZY_ARGS") == "1";
    internal bool AlwaysImpure(MethodDesc m) => Off || !s_noEntryCheck && _impure.GetOrAdd(m, ImpureForAnyArgs);

    /// <summary>Run's refusals that do not depend on the arguments: a static constructor it could start, no body it can
    /// evaluate, or a node it never allows in the blocks that always run (a substituted method is answered, not refused).</summary>
    bool ImpureForAnyArgs(MethodDesc m)
    {
        if (m.Signature.IsStatic && m.OwningType is MetadataType { HasStaticConstructor: true, IsBeforeFieldInit: false }) return true;
        if (_subs.Method(m) is not null) return false;
        var body = BodyOf(m);
        if (body == null || body.Regions.Count != 1 || body.Vars.Count != 0 || body.UsesLocAlloc) return true;
        return _entryForbidden.GetOrAdd(body, EntryForbidden);
    }

    static readonly bool s_noEntryCheck = Environment.GetEnvironmentVariable("IL2NATIVE_NO_PURE_ENTRY_CHECK") == "1";
    readonly System.Collections.Concurrent.ConcurrentDictionary<Body, bool> _entryForbidden = new();

    /// <summary>Whether the blocks that always run (the entry, and on from it while a block's only way on is unconditional) hold
    /// a node Allowed refuses under any constants.</summary>
    static bool EntryForbidden(Body body)
    {
        var seen = new HashSet<Block>();
        for (Block? b = body.Blocks[0]; b != null && seen.Add(b);)
        {
            foreach (var n in b.Code) if (NeverAllowed(n)) return true;
            Block? next = null;
            if (b.Succs.Count == 1 && (b.Term == null || b.Term.Op == Opc.Br)) next = b.Succs[0];
            b = next;
        }
        return false;
    }

    /// <summary>A node Allowed refuses whatever the constants are.</summary>
    static bool NeverAllowed(Node n) => n.Op switch
    {
        Opc.Arg or Opc.Const or Opc.LdNull or Opc.Cmp or Opc.Un or Opc.Br or Opc.BrIf or Opc.Switch or Opc.Ret or Opc.Bin or Opc.Call => false,
        Opc.Conv => n.A[0].Kind is not (VK.I32 or VK.I64 or VK.Ptr),
        _ => true,
    };

    static bool Allowed(Node n, Sccp s)
    {
        switch (n.Op)
        {
            case Opc.Arg: case Opc.Const: case Opc.LdNull: case Opc.Cmp: case Opc.Un:
            case Opc.Br: case Opc.BrIf: case Opc.Switch: case Opc.Ret:
                return true;
            case Opc.Bin:
                return !n.Ovf && (BinOp)n.Sub is not (BinOp.Div or BinOp.DivUn or BinOp.Rem or BinOp.RemUn) || s.ValueOf(n).IsConst;
            case Opc.Conv:
                return n.A[0].Kind is VK.I32 or VK.I64 or VK.Ptr && (!n.Ovf || s.ValueOf(n).IsConst);
            case Opc.Call:
                return s.IsRemovable(n) || s_pureCallsBreak;
            default:
                return false;
        }
    }

    static bool HasCycle(Body body, Sccp s)
    {
        var state = new Dictionary<Block, int>();
        bool Dfs(Block b)
        {
            state[b] = 1;
            foreach (var x in b.Succs)
            {
                if (!s.Executable(x)) continue;
                if (state.TryGetValue(x, out int st)) { if (st == 1) return true; continue; }
                if (Dfs(x)) return true;
            }
            state[b] = 2;
            return false;
        }
        return Dfs(body.Blocks[0]);
    }

    /// <summary>The callee's arguments bound to the call's constants.</summary>
    sealed class Bound(PureCalls p, Val[] args) : ISccpOracle
    {
        public Val Arg(Body body, int index) => index < args.Length ? args[index] : Val.Bottom;
        public Val StaticField(Node load) => Val.Bottom;
        public Val InstanceField(Node load) => Val.Bottom;
        public Val Call(Node call, Val[] a, out bool removable) => p.CallValue(call, a, out removable);
    }

    /// <summary>A call's value for the constant propagation: a substituted method's constant (the call stays: it may
    /// throw for a null receiver), or a pure static call's under constant arguments (the call goes).</summary>
    public Val CallValue(Node call, Val[] args, out bool removable)
    {
        removable = false;
        if (call.X is not MethodDesc m || (CallKind)call.Sub != CallKind.Direct) return Val.Bottom;
        // (Il2Native.Runtime.Generics' tests of the instantiation: the value lowering gives them, IlCompiler.cs, decided
        // here so that the branch they guard goes, and what it alone reaches with it. IL2NATIVE_NO_GENERICS_FOLD=1: not)
        if (!s_noGenericsFold && GenericsTest(m, call) is long g) { removable = true; return Val.Of(g); }
        if (m.Signature.IsStatic)
        {
            var (pure, v) = Evaluate(m, args);
            // (a call that takes a reference keeps its object alive until it is made: GC.KeepAlive's empty body is a
            // use, and with counting the end of a lifetime is observable through finalizers and weak references. Such
            // a call stays; only its value is known)
            bool keepsAlive = call.A.Any(a => Kinds.Counted(a.Type ?? m.Context.GetWellKnownType(WellKnownType.Object)) && a.Kind is VK.Ref or VK.Struct && a.Op is not (Opc.LdStr or Opc.LdNull));
            if (pure) { removable = !keepsAlive; return keepsAlive && v.State == Val.S.Bottom ? Val.Bottom : v; }
        }
        else if (!m.IsAbstract && (s_noLazyArgs || !AlwaysImpure(m)))
        {
            // (an instance method's value: the call stays, and with it the receiver's null check)
            var a = (Val[])args.Clone();
            if (a.Length > 0 && !m.OwningType.IsValueType) a[0] = Val.NonNull;
            var (pure, v) = Evaluate(m, a, valueOnly: true);
            if (pure && v.IsConst) return v;
        }
        if (_subs.Method(m) is { HasValue: true } st) return Val.Of(st.Value);
        return Val.Bottom;
    }
}
