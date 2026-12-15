#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Reach;

/// <summary>A value as the constant propagation knows it: not yet seen (Top), one integer constant (a null reference is
/// the constant 0 of a reference), an integer in a signed range (Range: V to Hi, both in the value's own width), a
/// reference known not null, or anything (Bottom).</summary>
public readonly struct Val : IEquatable<Val>
{
    /// <summary>Typed: null, or an object of exactly Type.</summary>
    public enum S : byte { Top, Const, NonNull, Typed, Bottom, Range }
    public readonly S State;
    public readonly long V;
    /// <summary>A Range's upper end (its lower is V).</summary>
    public readonly long Hi;
    /// <summary>A non-null reference's exact type, when known (a new object's, a literal's).</summary>
    public readonly Internal.TypeSystem.TypeDesc? Type;
    /// <summary>A non-null reference that is a known object: the Type object of a type (a TypeDesc), or a string
    /// literal's text (a string).</summary>
    public readonly object? Obj;
    Val(S s, long v, Internal.TypeSystem.TypeDesc? t = null, long hi = 0, object? obj = null) { State = s; V = v; Type = t; Hi = hi; Obj = obj; }
    /// <summary>A known object (Obj), of the exact type t when given.</summary>
    public static Val Object(object obj, Internal.TypeSystem.TypeDesc? t) => new(S.NonNull, 0, t, 0, obj);
    public static readonly Val Top = new(S.Top, 0), Bottom = new(S.Bottom, 0), NonNull = new(S.NonNull, 0), Null = new(S.Const, 0);
    public static Val Of(long v) => new(S.Const, v);
    public static Val Exact(Internal.TypeSystem.TypeDesc t) => new(S.NonNull, 0, t);
    /// <summary>An integer from lo to hi (a constant when they are one). Off by default, IL2NATIVE_RANGES=1 to turn on (with
    /// branch refinement and variable values): at six rounds they save under 50 B of hello world and cost compile time.</summary>
    public static Val Between(long lo, long hi) => lo == hi ? Of(lo) : NoRanges ? Bottom : new(S.Range, lo, null, hi);
    /// <summary>Ranges are off for the rounds unless IL2NATIVE_RANGES=1; inside the dataflow engine they are on
    /// (4.4: their cost was rounds, not the analysis): on a thread processing a node
    /// (RoundFacts.Current) or marked as the engine's (<see cref="EngineThread"/>, its replay).</summary>
    public static bool NoRanges => s_roundsNoRanges && !t_engine && RoundFacts.Current == null;
    static readonly bool s_roundsNoRanges = Environment.GetEnvironmentVariable("IL2NATIVE_RANGES") != "1";
    [ThreadStatic] static bool t_engine;
    /// <summary>This thread meets the dataflow engine's cells (Engine.Run sets it around its loop), so ranges are on.</summary>
    public static bool EngineThread { get => t_engine; set => t_engine = value; }
    public bool IsConst => State == S.Const;
    /// <summary>An integer constant or range: its ends.</summary>
    public bool IsInt(out long lo, out long hi)
    {
        if (State == S.Const) { lo = hi = V; return true; }
        if (State == S.Range) { lo = V; hi = Hi; return true; }
        lo = hi = 0;
        return false;
    }
    public static Val Meet(Val a, Val b)
    {
        if (a.State == S.Top) return b;
        if (b.State == S.Top) return a;
        if (a.Equals(b)) return a;
        // (two integers: the range of both; a null and a constant never meet here, references only have the constant 0)
        if (a.Type == null && b.Type == null && a.IsInt(out long al, out long ah) && b.IsInt(out long bl, out long bh))
            return Between(Math.Min(al, bl), Math.Max(ah, bh));
        // (a Type object is a RuntimeType (ProgramFacts.ExactClass): two of them, or one and an exact RuntimeType, meet at an exact
        // RuntimeType, which is below both. Read as untyped, GetType()'s value going from an exact receiver's typeof to the
        // RuntimeType of any receiver met lower than the value it went to: a descent the engine's check took for a rise)
        if (a.State == S.NonNull && b.State == S.NonNull) { var ta = ClassOf(a); return ta != null && ta == ClassOf(b) ? Exact(ta) : NonNull; }
        // (null, or one exact type: a receiver whose call has one implementation, or throws)
        var t = a.Type ?? b.Type;
        if (t != null && (a.Type == t || a.Equals(Null)) && (b.Type == t || b.Equals(Null))) return new(S.Typed, 0, t);
        return Bottom;
    }
    /// <summary>A non-null reference's exact class: its Type, or RuntimeType for a Type object.</summary>
    static Internal.TypeSystem.TypeDesc? ClassOf(Val v) => v.Type ?? (v.Obj is Internal.TypeSystem.TypeDesc td ? td.Context.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: false) : null);
    public bool Equals(Val o) => State == o.State && V == o.V && Type == o.Type && Hi == o.Hi && Equals(Obj, o.Obj);
    public override bool Equals(object? o) => o is Val v && Equals(v);
    public override int GetHashCode() => HashCode.Combine(State, V, Type, Hi, Obj);
    public override string ToString() => State == S.Const ? V.ToString() : State == S.Range ? V + ".." + Hi : Obj is Internal.TypeSystem.TypeDesc ot ? "typeof " + ot : Obj is string os ? "\"" + os + "\"" : Type != null ? State + " " + Type : State.ToString();
}

/// <summary>What the constant propagation asks of the whole program: an argument's value (constant arguments), a
/// call's value (a substitution, a pure call under constant arguments: with <c>removable</c> when the call can go
/// altogether), a static field's (an unwritten one, a substituted one).</summary>
public interface ISccpOracle
{
    Val Arg(MethodDesc method, int index);
    Val Call(FNode call, Val[] args, out bool removable);
    Val StaticField(FNode load);
    Val InstanceField(FNode load);
}

/// <summary>Sparse conditional constant propagation (Wegman and Zadeck) over one method's SSA IR: the blocks that can
/// run, given the constants the program supplies, and the value of each node in them. Integers are exact in their
/// width with the CLR's rules (wrapping, and nothing folded that would throw: a division by zero, an overflow-checked
/// operation out of range); references are null, known non-null, or unknown. Floating-point values are not folded.
/// The result is the facts for a second import (ImportFacts): each conditional branch and switch that goes one way,
/// and each static call that is pure under its constant arguments.
/// Over the flat body (Ir/Flat.cs): its state is arrays, a value per node index, a flag per block and per predecessor slot (an
/// edge that ran); what the body's lists give (each node's block, each variable's loads and stores, the handlers' entries) is the
/// body's FIndex and its users FUses, made once for a frozen body whatever number of solves read it.</summary>
public sealed class Sccp
{
    readonly FBody _body;
    readonly ISccpOracle _oracle;
    readonly FIndex _ix;
    readonly FUses _uses;
    readonly Val[] _val;
    /// <summary>A node has a value (a value that is Top counts: it was set).</summary>
    readonly bool[] _has;
    readonly bool[] _exec;
    /// <summary>The edges that ran, by predecessor slot (FIndex.PredBase): every slot of the same predecessor at once.</summary>
    readonly bool[] _edge;
    /// <summary>An edge whose source is not among its target's predecessors (none in a well-formed body), as (from, to).</summary>
    HashSet<(int, int)>? _strayEdges;
    readonly bool[] _removable;
    byte[]? _widened;
    Queue<(int From, int To)>? _cfg = new();
    Queue<int>? _ssa = new();
    readonly bool _noVarValues = Val.NoRanges;
    // (what else the solve reads, besides the body and the oracle's answers: whether a view is current, whether the dispatch facts are
    // wired; Replay asks them to be the same)
    readonly bool _current = RoundFacts.Current != null, _wired = Dataflow.DispatchFacts.Wired;

    Sccp(FBody body, ISccpOracle oracle, bool record)
    {
        _body = body; _oracle = oracle;
        _ix = body.Index; _uses = body.Uses;
        int n = body.NodeCount;
        _val = new Val[n]; _has = new bool[n]; _removable = new bool[n];
        _exec = new bool[body.BlockCount];
        _edge = new bool[_ix.PredSlots];
        if (record) _asked = [];
    }

    /// <summary>record: the oracle's answers are kept in the order asked, so that a later solve of the same body can be answered by
    /// <see cref="Replay"/>.</summary>
    public static Sccp Solve(FBody body, ISccpOracle oracle, bool record = false)
    {
        var s = new Sccp(body, oracle, record);
        s.Run();
        // (the work lists are empty at the end: not kept with a solve that is)
        s._cfg = null; s._ssa = null;
        return s;
    }

    // ---- ME-R4.19: a solve answered by the one before it. The solve is a function of the body, of the flags above and of the sequence of the
    // oracle's answers: each question it asks (which node, which arguments) follows from the body and the answers before it. So when every
    // question of the solve before, asked again in its order, gets the same answer, the solve now would ask exactly those questions and end
    // in the same state: the solve before is this one. Its questions are asked again through the oracle as the solve would ask them, so
    // every read the oracle logs (the engine's reads, which wake the node when they change) is logged as the solve would log it; a question
    // whose answer differs stops the replay, and the solve is made again: its first questions are the replay's, whose reads the engine's
    // context does not log twice (Engine.Ctx.Repeat), so the log is the solve's alone.

    /// <summary>A question the solve asked the oracle and its answer: Arg (method's argument Index), Call (node Node with Args), StaticField or
    /// InstanceField (node Node).</summary>
    readonly record struct Asked(byte Kind, int Node, int Index, Val[]? Args, Val Value, bool Removable);
    const byte AskArg = 0, AskCall = 1, AskStatic = 2, AskInstance = 3;
    List<Asked>? _asked;
    /// <summary>The solves answered by Replay (the engine's, the specialisation's).</summary>
    public static int Replayed, ReplayedSpecialised;

    /// <summary>The solve before, when every question it asked has the same answer from the oracle now (asked again in order, as a solve
    /// would ask them); null when one differs, the solve was not recorded, or what else it reads is not the same.</summary>
    public static Sccp? Replay(Sccp? before, FBody body, ISccpOracle oracle)
    {
        if (before?._asked is not { } asked) return null;
        if (before._body != body) return null;
        // (another oracle of the same kind (the compiler that specialises has a ProgramFacts of its own): the solve reads only its answers, and
        // whether it is a ProgramFacts; what is read of the oracle after the solve (Facts, Pointee) is read of this one: a copy bound to it)
        if (!ReferenceEquals(before._oracle, oracle) && before._oracle.GetType() != oracle.GetType()) return null;
        if (before._noVarValues != Val.NoRanges || before._current != (RoundFacts.Current != null) || before._wired != Dataflow.DispatchFacts.Wired) return null;
        var m = body.Method;
        for (int i = 0; i < asked.Count; i++)
        {
            var a = asked[i];
            switch (a.Kind)
            {
                case AskArg: if (!oracle.Arg(m, a.Index).Equals(a.Value)) return null; break;
                case AskCall:
                    var v = oracle.Call(body.Node(a.Node), a.Args!, out bool removable);
                    if (!v.Equals(a.Value) || removable != a.Removable) return null;
                    break;
                case AskStatic: if (!oracle.StaticField(body.Node(a.Node)).Equals(a.Value)) return null; break;
                default: if (!oracle.InstanceField(body.Node(a.Node)).Equals(a.Value)) return null; break;
            }
        }
        return ReferenceEquals(before._oracle, oracle) ? before : new Sccp(before, oracle);
    }

    /// <summary>The solve s bound to another oracle (Replay): its state shared, read only.</summary>
    Sccp(Sccp s, ISccpOracle oracle)
    {
        _body = s._body; _oracle = oracle; _ix = s._ix; _uses = s._uses; _val = s._val; _has = s._has; _exec = s._exec; _edge = s._edge;
        _strayEdges = s._strayEdges; _removable = s._removable; _widened = s._widened; _noVarValues = s._noVarValues; _noRefine = s._noRefine;
        _current = s._current; _wired = s._wired; _asked = s._asked; _cfg = null; _ssa = null;
    }

    Val AskedArg(int index)
    {
        var v = _oracle.Arg(_body.Method, index);
        _asked?.Add(new(AskArg, 0, index, null, v, false));
        return v;
    }

    public FBody Body => _body;

    // (a Val's default is Top)
    public Val ValueOf(FNode n) => n.IsNull ? Val.Top : _val[n.Ix];

    /// <summary>The value of n's operand i where n uses it: its value narrowed by the branches that lead to n's block
    /// (Refined), or, for a phi, to the edge the operand comes in on.</summary>
    public Val Operand(FNode n, int i)
    {
        var x = n.Arg(i);
        var v = ValueOf(x);
        int b;
        if (_noRefine || x.IsNull || (b = _ix.BlockOf[n.Ix]) < 0) return v;
        var preds = _body.Block(b).Preds;
        if (n.Op == Opc.Phi) return i < preds.Count ? Refined(x, v, preds[i].Ix, b) : v;
        return preds.Count == 1 ? Refined(x, v, preds[0].Ix, b) : v;
    }

    readonly bool _noRefine = Val.NoRanges;

    /// <summary>Branch refinement (the π-nodes of e-SSA, without renaming): an integer x reaching a block through the
    /// edge from..to, and through each single-predecessor edge above it, is narrowed by every conditional branch on
    /// those edges that compares x with a constant (`if (n &lt;= 0) return 0; ... return n`: n is 1 or more after it).
    /// A handler's entry, whose predecessors are not its only way in, stops the walk.</summary>
    Val Refined(FNode x, Val v, int from, int to)
    {
        if (x.Kind is not (VK.I32 or VK.I64 or VK.Ptr)) return v;
        bool w32 = Is32(x.Kind);
        long lo, hi;
        if (v.IsInt(out long vl, out long vh)) { lo = vl; hi = vh; }
        else if (v.State == Val.S.Bottom) { lo = w32 ? int.MinValue : long.MinValue; hi = w32 ? int.MaxValue : long.MaxValue; }
        else return v;
        long olo = lo, ohi = hi;
        var entries = _ix.RegionEntry;
        for (int step = 0; step < 32; step++)
        {
            if (entries[to]) break;
            Constrain(x, _body.Block(from), _body.Block(to), w32, ref lo, ref hi);
            var fp = _body.Block(from).Preds;
            if (fp.Count != 1 || entries[from]) break;
            to = from;
            from = fp[0].Ix;
        }
        if (lo > hi) return v; // (an edge no value takes: left to the edges' own executability)
        if (lo == olo && hi == ohi) return v;
        return Val.Between(lo, hi);
    }

    static void Constrain(FNode x, FBlock from, FBlock to, bool w32, ref long lo, ref long hi)
    {
        var t = from.Term;
        var succs = from.Succs;
        if (t.IsNull || t.Op != Opc.BrIf || succs.Count != 2 || succs[0] == succs[1]) return;
        var c = t.Arg(0);
        if (c.IsNull || c.Op != Opc.Cmp || c.ArgCount != 2) return;
        bool taken = succs[0] == to;
        var op = (CmpOp)c.Sub;
        var c0 = c.Arg(0); var c1 = c.Arg(1);
        long k;
        if (c0 == x && !c1.IsNull && c1.Op == Opc.Const) k = c1.I;
        else if (c1 == x && !c0.IsNull && c0.Op == Opc.Const)
        {
            k = c0.I;
            op = op switch
            {
                CmpOp.Lt => CmpOp.Gt, CmpOp.Gt => CmpOp.Lt, CmpOp.Le => CmpOp.Ge, CmpOp.Ge => CmpOp.Le,
                CmpOp.LtUn => CmpOp.GtUn, CmpOp.GtUn => CmpOp.LtUn, CmpOp.LeUn => CmpOp.GeUn, CmpOp.GeUn => CmpOp.LeUn, _ => op,
            };
        }
        else return;
        if (Is32(c0.Kind) != Is32(c1.Kind)) return;
        if (w32) k = (int)k;
        long min = w32 ? int.MinValue : long.MinValue, max = w32 ? int.MaxValue : long.MaxValue;
        // (the constraint the edge gives, as a range; none when it says nothing a range can hold)
        long cl = min, ch = max;
        if (!taken) op = op switch
        {
            CmpOp.Lt => CmpOp.Ge, CmpOp.Ge => CmpOp.Lt, CmpOp.Gt => CmpOp.Le, CmpOp.Le => CmpOp.Gt,
            CmpOp.Eq => CmpOp.Ne, CmpOp.Ne => CmpOp.Eq,
            CmpOp.LtUn => CmpOp.GeUn, CmpOp.GeUn => CmpOp.LtUn, CmpOp.GtUn => CmpOp.LeUn, CmpOp.LeUn => CmpOp.GtUn, _ => op,
        };
        switch (op)
        {
            case CmpOp.Lt: if (k == min) return; ch = k - 1; break;
            case CmpOp.Le: ch = k; break;
            case CmpOp.Gt: if (k == max) return; cl = k + 1; break;
            case CmpOp.Ge: cl = k; break;
            case CmpOp.Eq: cl = ch = k; break;
            // (unsigned against a non-negative constant: x below it is x in 0 .. k - 1)
            case CmpOp.LtUn when k > 0: cl = 0; ch = k - 1; break;
            case CmpOp.LeUn when k >= 0: cl = 0; ch = k; break;
            default: return;
        }
        lo = Math.Max(lo, cl);
        hi = Math.Min(hi, ch);
    }
    public bool Executable(FBlock b) => _exec[b.Ix];
    /// <summary>The block of this index can run.</summary>
    public bool Executable(int block) => _exec[block];
    public bool IsRemovable(FNode call) => _removable[call.Ix];

    /// <summary>The blocks of the body's list that can run, in its order.</summary>
    public IEnumerable<FBlock> ExecutableBlocks
    {
        get
        {
            var blocks = _body.Blocks;
            for (int i = 0; i < blocks.Count; i++) { var b = blocks[i]; if (_exec[b.Ix]) yield return b; }
        }
    }

    /// <summary>The facts for the second import, or null when nothing was decided.</summary>
    public static ImportFacts? Facts(Sccp s)
    {
        var body = s._body;
        var f = new ImportFacts();
        bool engine = RoundFacts.Current != null;
        bool sites = RoundFacts.Current != null;
        foreach (var b in body.Blocks)
        {
            if (!s._exec[b.Ix] || b.ILStart < 0) continue;
            var t = b.Term;
            if (t.IsNull) continue;
            if (t.Op is Opc.BrIf or Opc.Switch && !b.NoBranchFact && s.Taken(b) is int i && TwoWays(b.Succs)) f.BranchTo[b.ILStart] = b.Succs[i].ILStart;
            // (the engine: a branch whose condition is Top runs neither way yet, ImportFacts.NoWay)
            else if (t.Op is Opc.BrIf or Opc.Switch && !b.NoBranchFact && RoundFacts.Current != null && s.ValueOf(t.Arg(0)).State == Val.S.Top) f.BranchTo[b.ILStart] = ImportFacts.NoWay;
            foreach (var n in b.Code)
            {
                int na = n.ArgCount;
                // (the engine: a dispatch's arguments, passed on to the slot's implementations; Dataflow/TypeSets.cs. Recorded
                // whatever else the call is: a virtual call may also give a known object below, a Type's FullName)
                if (sites && n.Op == Opc.Call && (CallKind)n.Sub != CallKind.Direct && n.X is MethodDesc slot)
                {
                    var a = new Val[na];
                    for (int k = 0; k < a.Length; k++) a[k] = s.Operand(n, k);
                    f.Sites.Add((slot, a));
                }
                // (a virtual call on a receiver of one exact class: a direct call of its implementation, ProgramFacts.Devirtualize)
                if (n.Op == Opc.Call && (CallKind)n.Sub != CallKind.Direct && n.ILOffset >= 0 && s._oracle is ProgramFacts dpf && na > 0)
                {
                    var a = new Val[na];
                    for (int k = 0; k < a.Length; k++) a[k] = s.Operand(n, k);
                    if (dpf.Devirtualize(n, a) is { } dv) f.Devirt[n.ILOffset] = dv;
                }
                if (n.Op is Opc.CastClass or Opc.IsInst && engine && n.ILOffset >= 0 && n.X is TypeDesc ct && CastProven(s.Operand(n, 0), ct))
                {
                    f.Casts.Add(n.ILOffset);
                    CastObserver?.Invoke(body.Method, n.ILOffset, true);
                    if (Trace) Console.Error.WriteLine($"values: cast proved in {body.Method} at IL_{n.ILOffset:x4}: {s.Operand(n, 0)} to {ct}");
                }
                else if (n.Op is Opc.CastClass or Opc.IsInst && engine && n.X is TypeDesc kt && (Trace || CastObserver != null))
                {
                    CastObserver?.Invoke(body.Method, n.ILOffset, false);
                    if (Trace) Console.Error.WriteLine($"values: cast kept in {body.Method} at IL_{n.ILOffset:x4}: {s.Operand(n, 0)} to {kt}");
                }
                // (the engine: the value behind the receiver of a primitive's method; ReceiverValue)
                else if (sites && n.Op == Opc.Call && (CallKind)n.Sub == CallKind.Direct && n.X is MethodDesc pm && IsPrimitiveMethod(pm) && na > 0)
                    f.Receivers.Add((pm, s.Pointee(n.Arg(0))));
                else if (n.Op == Opc.Call && s._removable[n.Ix] && n.ILOffset >= 0 && (n.Kind == VK.Void || s.ValueOf(n).IsConst && n.Kind is VK.I32 or VK.I64))
                    f.Calls[n.ILOffset] = (n.Kind, s.ValueOf(n).V);
                // (a call whose value is a known object: the Type object of a type, a string)
                else if (n.Op == Opc.Call && s._removable[n.Ix] && n.ILOffset >= 0 && n.Kind == VK.Ref && s.ValueOf(n).Obj is { } obj)
                    f.Objects[n.ILOffset] = obj;
                // (a format call's arguments of an exact type, for the format lowering's typed holes)
                else if (n.Op == Opc.Call && n.ILOffset >= 0 && n.X is MethodDesc fm && Importer.IsFormatCall(fm) && na == fm.Signature.Length)
                {
                    var vals = new Val[na - 1];
                    bool any = false;
                    // (in the engine also a value that is Top (no contribution yet) or null: the format lowering takes it as a null
                    // hole, so it only gains code as the value descends)
                    for (int k = 1; k < na; k++)
                    {
                        vals[k - 1] = s.Operand(n, k);
                        any |= vals[k - 1].Type != null || (RoundFacts.Current != null && (vals[k - 1].State == Val.S.Top || vals[k - 1].Equals(Val.Null)));
                    }
                    if (any) f.FormatArgs[n.ILOffset] = vals;
                }
            }
        }
        return f.IsEmpty && f.Sites.Count == 0 && f.Receivers.Count == 0 ? null : f;
    }

    /// <summary>The successors are not all one block.</summary>
    static bool TwoWays(FList<FBlock> succs)
    {
        var ixs = succs.Ixs;
        for (int i = 1; i < ixs.Length; i++) if (ixs[i] != ixs[0]) return true;
        return false;
    }

    /// <summary>IL2NATIVE_VALUES_TRACE=1: what the engine's facts prove (casts, dispatch arguments), on stderr.</summary>
    /// <summary>Tests (ValuesDataflowChecks): each engine solve's verdict on a castclass/isinst, (method, IL offset, proved).</summary>
    public static Action<MethodDesc, int, bool>? CastObserver;
    internal static readonly bool Trace = Environment.GetEnvironmentVariable("IL2NATIVE_VALUES_TRACE") == "1";

    /// <summary>A cast to t of a value with this fact succeeds without a test: the value is null, or an object of a type
    /// that converts to t (an exact type, or null-or-that-type); or Top, read as the optimistic end (no value has reached
    /// the cast yet: as values arrive the fact can only fail, which brings the test back, more code, never less).
    /// Not across shared generic code (a canonical type stands for many).</summary>
    public static bool CastProven(Val v, TypeDesc t)
    {
        if (v.State == Val.S.Top || v.Equals(Val.Null)) return true;
        if (v.Type is not { } vt || v.State is not (Val.S.NonNull or Val.S.Typed) || v.Obj != null) return false;
        if (t.IsNullable || vt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return false;
        if (vt.IsCanonicalSubtype(CanonicalFormKind.Any) || t.IsCanonicalSubtype(CanonicalFormKind.Any)) return false;
        return vt.CanCastTo(t);
    }

    /// <summary>An instance method of a primitive (int, char, bool, ...: readonly structs, whose methods never write their
    /// value through this): its receiver is an address, and the value behind it is a fact of its own, the cell ('a', m, -1)
    /// (the dataflow engine only; DispatchFacts contributes it). `value.ToString(provider)` in TextWriter.Write(int) is
    /// one: the 42 of Console.WriteLine(42) reaches Number.FormatInt32 through it.</summary>
    internal static bool IsPrimitiveMethod(MethodDesc m) => !m.Signature.IsStatic && m.OwningType is MetadataType { IsPrimitive: true, IsEnum: false } o
        && o.HasCustomAttribute("System.Runtime.CompilerServices", "IsReadOnlyAttribute");

    static bool IsThis(FNode a) => !a.IsNull && a.Op == Opc.Arg && a.I == 0;

    /// <summary>The engine reads ('a', m, -1) for a load of a primitive's value field through this (null: not that load).</summary>
    Val? ReceiverField(FNode n)
    {
        if (RoundFacts.Current == null || !Dataflow.DispatchFacts.Wired || _oracle is not ProgramFacts || n.ArgCount == 0 || !IsThis(n.Arg(0))) return null;
        var m = _body.Method;
        if (!IsPrimitiveMethod(m)) return null;
        // (ldarg.0; ldfld m_value, or ldarg.0; ldind of the primitive itself)
        if (n.Op == Opc.LdFld ? n.X is not FieldDesc { IsStatic: false } f || f.OwningType != m.OwningType : n.Type != m.OwningType) return null;
        var v = AskedArg(-1);
        if (Trace) Console.Error.WriteLine($"values: {m} reads its receiver: {v}");
        return v;
    }

    /// <summary>The value at an address passed as a primitive method's receiver: a variable whose address goes only to such
    /// calls (so nothing writes it but its stores), or this method's own receiver passed on; Bottom otherwise.</summary>
    Val Pointee(FNode addr)
    {
        if (IsThis(addr) && IsPrimitiveMethod(_body.Method)) return _oracle.Arg(_body.Method, -1);
        if (addr.Op != Opc.LocA || addr.I < 0 || addr.I >= _body.VarCount) return Val.Bottom;
        int slot = (int)addr.I;
        var v = _body.Var(slot);
        if (!AddressOnlyToPrimitives(slot)) return Val.Bottom;
        // (an argument's own storage starts as the argument; a local as zero; then every store that can run)
        // (the copy of an address-taken argument into its frame slot, Importer, is such a first store)
        var val = v.ArgIndex >= 0 ? _oracle.Arg(_body.Method, v.ArgIndex) : StoredFirst(slot, Opc.LocA) ? Val.Top : Val.Of(0);
        foreach (int st in _ix.Stores(slot))
        {
            var sn = _body.Node(st);
            if (_exec[_ix.BlockOf[st]] && sn.ArgCount > 0) val = Val.Meet(val, Operand(sn, 0));
        }
        return val;
    }

    /// <summary>Whether an integer variable's address goes only to primitives' methods as their receiver (readonly: they never
    /// write through it), so that nothing writes the variable but its own stores.</summary>
    bool AddressOnlyToPrimitives(int slot)
    {
        if (_body.Var(slot).Kind is not (VK.I32 or VK.I64)) return false;
        foreach (var b in _body.Blocks)
        {
            foreach (var x in b.Phis) if (!AddressToPrimitive(x, slot)) return false;
            foreach (var x in b.Code) if (!AddressToPrimitive(x, slot)) return false;
        }
        return true;
    }

    /// <summary>AddressOnlyToPrimitives for one node: not the variable's address, or one each use takes only as a primitive's receiver.</summary>
    bool AddressToPrimitive(FNode x, int slot)
    {
        if (x.Op != Opc.LocA || x.I != slot) return true;
        foreach (int ui in _uses.Of(x))
        {
            var u = _body.Node(ui);
            if (!(u.Op == Opc.Call && (CallKind)u.Sub == CallKind.Direct && u.X is MethodDesc um && IsPrimitiveMethod(um) && u.Arg(0) == x)) return false;
            for (int i = 1, c = u.ArgCount; i < c; i++) if (u.Arg(i) == x) return false;
        }
        return true;
    }

    /// <summary>Whether a variable is stored in the entry block before any use of it there (a load, or its address: use), so
    /// that its zero start is never seen: every path from the entry passes the store first. (The engine only: the rounds keep
    /// their zero start, so the default build is unchanged.)</summary>
    bool StoredFirst(int slot, Opc use)
    {
        var blocks = _body.Blocks;
        if (blocks.Count == 0) return false;
        // (the entry's straight line: each block the only successor of the one before, and that one its only predecessor)
        var seen = new bool[_body.BlockCount];
        for (var b = blocks[0]; !seen[b.Ix]; b = b.Succs[0])
        {
            seen[b.Ix] = true;
            if (b.Phis.Count > 0) return false;
            foreach (var x in b.Code)
            {
                if ((x.Op == use || x.Op is Opc.LocA or Opc.VarLd) && x.I == slot) return false;
                if (x.Op == Opc.VarSt && x.I == slot) return true;
            }
            if (b.Succs.Count != 1 || b.Succs[0].Preds.Count != 1) return false;
        }
        return false;
    }

    void Run()
    {
        var _cfg = this._cfg!; var _ssa = this._ssa!;
        _cfg.Enqueue((-1, _body.Blocks[0].Ix));
        while (_cfg.Count > 0 || _ssa.Count > 0)
        {
            while (_cfg.Count > 0)
            {
                var (from, to) = _cfg.Dequeue();
                if (from >= 0 && !AddEdge(from, to)) continue;
                var tb = _body.Block(to);
                if (!_exec[to])
                {
                    _exec[to] = true;
                    foreach (var n in tb.Phis) Visit(n);
                    foreach (var n in tb.Code) Visit(n);
                    if (tb.Term.IsNull) foreach (int s in tb.Succs.Ixs) _cfg.Enqueue((to, s));
                    foreach (int h in _ix.HandlersOf(to)) _cfg.Enqueue((-1, h));
                }
                else foreach (var n in tb.Phis) Visit(n);
            }
            while (_ssa.Count > 0)
            {
                int n = _ssa.Dequeue();
                if (_exec[_ix.BlockOf[n]]) Visit(_body.Node(n));
            }
        }
    }

    /// <summary>The edge from..to ran: false when it had already.</summary>
    bool AddEdge(int from, int to)
    {
        var preds = _body.Block(to).Preds.Ixs;
        int at = preds.IndexOf(from);
        if (at < 0) return (_strayEdges ??= []).Add((from, to));
        int pb = _ix.PredBase[to];
        if (_edge[pb + at]) return false;
        for (int j = at; j < preds.Length; j++) if (preds[j] == from) _edge[pb + j] = true;
        return true;
    }

    void Visit(FNode n)
    {
        if (n.IsTerminator) { Branch(n); return; }
        // (a store that can run: the variable's loads again)
        if (n.Op == Opc.VarSt) { foreach (int l in _ix.Loads(n.I)) _ssa!.Enqueue(l); return; }
        if (!n.HasValue && n.Op != Opc.Call) return;
        var v = Eval(n);
        int ix = n.Ix;
        var old = _val[ix];
        // (monotone: a value only goes down)
        v = Val.Meet(old, v);
        if (v.Equals(old) && _has[ix]) return;
        // (a range that keeps widening, a loop's counter: anything, after a few steps, so the solve ends)
        if (v.State == Val.S.Range && old.State is Val.S.Range or Val.S.Const && ++(_widened ??= new byte[_val.Length])[ix] > 3) v = Val.Bottom;
        _val[ix] = v; _has[ix] = true;
        foreach (int u in _uses.Of(n)) _ssa!.Enqueue(u);
    }

    int? Taken(FBlock b)
    {
        var t = b.Term;
        var c = ValueOf(t.Arg(0));
        if (!c.IsConst) return null;
        if (t.Op == Opc.BrIf) return c.V != 0 ? 0 : 1;
        int cases = b.Succs.Count - 1;
        return (ulong)(uint)c.V < (ulong)cases ? (int)(uint)c.V : cases;
    }

    void Branch(FNode t)
    {
        int bi = _ix.BlockOf[t.Ix];
        var b = _body.Block(bi);
        if (t.Op is Opc.BrIf or Opc.Switch)
        {
            var c = ValueOf(t.Arg(0));
            if (c.State == Val.S.Top) return;
            if (Taken(b) is int i) { _cfg!.Enqueue((bi, b.Succs[i].Ix)); return; }
        }
        foreach (int s in b.Succs.Ixs) _cfg!.Enqueue((bi, s));
    }

    Val Eval(FNode n)
    {
        switch (n.Op)
        {
            case Opc.Const: return n.Kind is VK.I32 or VK.Ptr ? Val.Of((int)n.I) : n.Kind == VK.I64 ? Val.Of(n.I) : Val.Bottom;
            case Opc.LdNull: return Val.Null;
            // (a box of a Nullable<T> without a value is null)
            // (a box of a value type is an object of exactly that type)
            // (a universal value's box may be null, like a Nullable's: Kinds.BoxMayBeNull)
            case Opc.Box: return (n.X is TypeDesc bt && Kinds.BoxMayBeNull(bt) || n.Type is { IsNullable: true }) ? Val.Bottom
                : n.X is TypeDesc { IsValueType: true } vt && !vt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) ? Val.Exact(vt) : Val.NonNull;
            case Opc.TypeOf: return n.X is Internal.TypeSystem.TypeDesc tt && n.I == 0 ? Val.Object(tt, null) : Val.NonNull;
            case Opc.LdStr when n.X is string lit: return Val.Object(lit, n.Type);
            case Opc.LdStr: case Opc.NewArr: return n.Type is { } st ? Val.Exact(st) : Val.NonNull;
            case Opc.NewObj: return n.Kind == VK.Ref ? (n.Type is { } nt ? Val.Exact(nt) : Val.NonNull) : Val.Bottom;
            case Opc.Arg: return AskedArg((int)n.I);
            case Opc.Phi:
            {
                int bi = _ix.BlockOf[n.Ix];
                int np = _body.Block(bi).Preds.Count, pb = _ix.PredBase[bi];
                var v = Val.Top;
                for (int i = 0, c = n.ArgCount; i < c; i++)
                    if (!n.Arg(i).IsNull && i < np && _edge[pb + i])
                    {
                        v = Val.Meet(v, Operand(n, i));
                    }
                return v;
            }
            case Opc.Bin: return Bin(n, Operand(n, 0), Operand(n, 1));
            case Opc.Un:
            {
                var a = Operand(n, 0);
                if (a.State == Val.S.Top) return Val.Top;
                if (!a.IsConst || n.Kind is not (VK.I32 or VK.I64 or VK.Ptr)) return Val.Bottom;
                long r = (UnOp)n.Sub == UnOp.Neg ? unchecked(-a.V) : ~a.V;
                return Val.Of(Narrow(r, n.Kind));
            }
            case Opc.Cmp: return Cmp(n, Operand(n, 0), Operand(n, 1));
            case Opc.Conv: return Conv(n, Operand(n, 0));
            case Opc.IsInst: case Opc.CastClass:
            {
                var a = Operand(n, 0);
                if (a.State == Val.S.Top) return Val.Top;
                if (a.Equals(Val.Null)) return Val.Null;
                // (an object of a known exact type: the test is decided; a failed cast throws, so its value is not known)
                // (a canonical target in shared code (isinst __Canon, List<__Canon>) is the made instance's argument, known only at run
                // time: not decided (f596: Ask<__Canon>.Query's `o is T` over a C5 folded to false))
                if (a.Type != null && n.X is Internal.TypeSystem.TypeDesc u && !u.IsCanonicalSubtype(Internal.TypeSystem.CanonicalFormKind.Any))
                    return a.Type.CanCastTo(u) ? a : n.Op == Opc.IsInst ? Val.Null : Val.Bottom;
                return Val.Bottom;
            }
            case Opc.VarLd: return VarValue((int)n.I);
            case Opc.LdSFld: { var sv = _oracle.StaticField(n); _asked?.Add(new(AskStatic, n.Ix, 0, null, sv, false)); return sv; }
            case Opc.LdFld:
            {
                if (ReceiverField(n) is { } rv) return rv;
                var iv = _oracle.InstanceField(n);
                _asked?.Add(new(AskInstance, n.Ix, 0, null, iv, false));
                return iv;
            }
            case Opc.LdInd: return ReceiverField(n) ?? Val.Bottom;
            case Opc.Call:
            {
                var args = new Val[n.ArgCount];
                for (int i = 0; i < args.Length; i++) { args[i] = Operand(n, i); if (args[i].State == Val.S.Top) return Val.Top; }
                if (TypeEquality(n, args) is { } eq) { _removable[n.Ix] = true; return eq; }
                var v = _oracle.Call(n, args, out bool removable);
                _asked?.Add(new(AskCall, n.Ix, 0, args, v, removable));
                _removable[n.Ix] = removable;
                return v;
            }
            default: return Val.Bottom;
        }
    }

    /// <summary>Type.op_Equality and op_Inequality of two type objects the values know (typeof, through arguments and
    /// variables: CultureInfo.GetFormat(typeof(NumberFormatInfo)) never reaches its DateTimeFormat): a constant, as the importer
    /// folds two typeof operands next to the call. Each exact type has one type object, so the same type is the same object
    /// and two types are two objects. Null: not such a call.</summary>
    static Val? TypeEquality(FNode n, Val[] args)
    {
        if (args.Length != 2 || n.X is not MethodDesc m || m.GetName() is not ("op_Equality" or "op_Inequality")
            || m.OwningType is not Internal.TypeSystem.MetadataType mt || mt.GetName() != "Type" || mt.GetNamespace() != "System") return null;
        if (args[0].Obj is not Internal.TypeSystem.TypeDesc a || args[1].Obj is not Internal.TypeSystem.TypeDesc b) return null;
        if (a.IsCanonicalSubtype(Internal.TypeSystem.CanonicalFormKind.Any) || b.IsCanonicalSubtype(Internal.TypeSystem.CanonicalFormKind.Any)) return null;
        bool same = a == b;
        return Val.Of((m.GetName() == "op_Equality") == same ? 1 : 0);
    }

    Val VarValue(int slot)
    {
        if (_noVarValues || slot < 0 || slot >= _body.VarCount) return Val.Bottom;
        var var = _body.Var(slot);
        if (var.ArgIndex >= 0 || var.Kind is not (VK.I32 or VK.I64 or VK.Ptr or VK.Ref)) return Val.Bottom;
        // (a variable in the frame: its address taken. The engine follows one whose address only primitives' methods read)
        if (var.InFrame && !(RoundFacts.Current != null && AddressOnlyToPrimitives(slot))) return Val.Bottom;
        // (an argument's variable is written with the argument at the entry, before any load: it has no zero to start
        // with; a local starts as zero)
        bool isArg = false;
        int entry = _body.Blocks[0].Ix;
        foreach (int st in _ix.Stores(slot))
        {
            var sn = _body.Node(st);
            if (sn.ArgCount > 0 && sn.Arg(0).Op == Opc.Arg && _ix.BlockOf[st] == entry) { isArg = true; break; }
        }
        var v = isArg || RoundFacts.Current != null && StoredFirst(slot, Opc.VarLd) ? Val.Top : var.Kind == VK.Ref ? Val.Null : Val.Of(0);
        foreach (int st in _ix.Stores(slot))
        {
            var sn = _body.Node(st);
            if (_exec[_ix.BlockOf[st]] && sn.ArgCount > 0) v = Val.Meet(v, Operand(sn, 0));
        }
        return v;
    }

    static bool Is32(VK k) => k is VK.I32 or VK.Ptr;
    static long Narrow(long v, VK k) => Is32(k) ? (int)v : v;

    /// <summary>The operation's absorbing element as one operand gives the result whatever the other one is: x and 0 is 0, x
    /// or all ones is all ones, x times 0 is 0 (not the checked form). Roslyn compiles `Switch() &amp;&amp; local` with a
    /// compile-time switch to a bitwise and. Null: no such operand.</summary>
    static Val? Absorbed(FNode n, Val a, Val b)
    {
        if (n.Kind is not (VK.I32 or VK.I64 or VK.Ptr) || n.Ovf) return null;
        bool w32 = Is32(n.Kind);
        bool Is(Val v, long k) => v.IsConst && (w32 ? (int)v.V == (int)k : v.V == k);
        switch ((BinOp)n.Sub)
        {
            case BinOp.And when Is(a, 0) || Is(b, 0): return Val.Of(0);
            case BinOp.Or when Is(a, -1) || Is(b, -1): return Val.Of(-1);
            case BinOp.Mul when Is(a, 0) || Is(b, 0): return Val.Of(0);
            default: return null;
        }
    }

    static Val Bin(FNode n, Val a, Val b)
    {
        if (a.State == Val.S.Top || b.State == Val.S.Top) return Val.Top;
        if (!(a.IsConst && b.IsConst) && Absorbed(n, a, b) is { } absorbed) return absorbed;
        if (n.Kind is VK.I32 or VK.I64 or VK.Ptr && !(a.IsConst && b.IsConst) && a.IsInt(out long al, out long ah) && b.IsInt(out long bl, out long bh))
            return BinRange(n, al, ah, bl, bh);
        if (!a.IsConst || !b.IsConst || n.Kind is not (VK.I32 or VK.I64 or VK.Ptr)) return Val.Bottom;
        bool w32 = Is32(n.Kind);
        long x = a.V, y = b.V;
        ulong ux = w32 ? (uint)x : (ulong)x, uy = w32 ? (uint)y : (ulong)y;
        var op = (BinOp)n.Sub;
        if (n.Ovf)
        {
            // add.ovf, sub.ovf, mul.ovf: folded only in range (out of range it throws)
            Int128 r = op switch
            {
                BinOp.Add => n.Unsigned ? (Int128)ux + uy : (Int128)x + y,
                BinOp.Sub => n.Unsigned ? (Int128)ux - uy : (Int128)x - y,
                BinOp.Mul => n.Unsigned ? (Int128)ux * uy : (Int128)x * y,
                _ => Int128.MinValue,
            };
            if (r == Int128.MinValue) return Val.Bottom;
            Int128 lo = n.Unsigned ? 0 : w32 ? int.MinValue : long.MinValue;
            Int128 hi = n.Unsigned ? (w32 ? uint.MaxValue : ulong.MaxValue) : (w32 ? int.MaxValue : long.MaxValue);
            if (r < lo || r > hi) return Val.Bottom;
            return Val.Of(Narrow((long)(ulong)(UInt128)(r & ulong.MaxValue), n.Kind));
        }
        int mask = w32 ? 31 : 63;
        long res;
        switch (op)
        {
            case BinOp.Add: res = unchecked(x + y); break;
            case BinOp.Sub: res = unchecked(x - y); break;
            case BinOp.Mul: res = unchecked(x * y); break;
            case BinOp.And: res = x & y; break;
            case BinOp.Or: res = x | y; break;
            case BinOp.Xor: res = x ^ y; break;
            case BinOp.Shl: res = x << (int)(y & mask); break;
            case BinOp.Shr: res = w32 ? (int)x >> (int)(y & mask) : x >> (int)(y & mask); break;
            case BinOp.ShrUn: res = (long)(ux >> (int)(y & mask)); break;
            case BinOp.Div: case BinOp.Rem:
                // (a division by zero or MinValue / -1 throws: not folded)
                if (y == 0 || y == -1 && x == (w32 ? int.MinValue : long.MinValue)) return Val.Bottom;
                res = op == BinOp.Div ? x / y : x % y; break;
            case BinOp.DivUn: case BinOp.RemUn:
                if (uy == 0) return Val.Bottom;
                res = (long)(op == BinOp.DivUn ? ux / uy : ux % uy); break;
            default: return Val.Bottom;
        }
        return Val.Of(Narrow(res, n.Kind));
    }

    /// <summary>A binary operation of two integer ranges: add and sub when no value of the ranges can wrap (nor, for
    /// the checked forms, throw), and and with a non-negative constant; anything else is not known.</summary>
    static Val BinRange(FNode n, long al, long ah, long bl, long bh)
    {
        bool w32 = Is32(n.Kind);
        Int128 min = w32 ? int.MinValue : long.MinValue, max = w32 ? int.MaxValue : long.MaxValue;
        if (n.Unsigned) return Val.Bottom;
        Int128 lo, hi;
        switch ((BinOp)n.Sub)
        {
            case BinOp.Add: lo = (Int128)al + bl; hi = (Int128)ah + bh; break;
            case BinOp.Sub: lo = (Int128)al - bh; hi = (Int128)ah - bl; break;
            // (a non-negative range below the mask's lowest set bit: none of its values has a bit of the mask, so 0;
            // Unsigned, so a sign-bit mask counts as the highest bit.)
            case BinOp.And when !n.Ovf && bl == bh && al >= 0 && BelowMask(ah, bl, w32): return Val.Of(0);
            case BinOp.And when !n.Ovf && al == ah && bl >= 0 && BelowMask(bh, al, w32): return Val.Of(0);
            case BinOp.And when !n.Ovf && bl == bh && bl >= 0: lo = 0; hi = al >= 0 ? Math.Min(ah, bl) : bl; break;
            case BinOp.And when !n.Ovf && al == ah && al >= 0: lo = 0; hi = bl >= 0 ? Math.Min(bh, al) : al; break;
            default: return Val.Bottom;
        }
        if (lo < min || hi > max) return Val.Bottom;
        return Val.Between((long)lo, (long)hi);
    }

    /// <summary>Whether every value from 0 to hi lies below the mask's lowest set bit (false for a mask of 0).</summary>
    static bool BelowMask(long hi, long mask, bool w32)
    {
        ulong m = w32 ? (uint)mask : (ulong)mask;
        return m != 0 && (ulong)hi < (m & (~m + 1));
    }

    /// <summary>A comparison of two integer ranges: decided when it holds for every pair of their values or for none
    /// (an unsigned one only when both ranges are non-negative, where it is the signed one).</summary>
    static Val CmpRange(CmpOp op, long al, long ah, long bl, long bh)
    {
        if (op is CmpOp.GtUn or CmpOp.GeUn or CmpOp.LtUn or CmpOp.LeUn)
        {
            if (al < 0 || bl < 0) return Val.Bottom;
            op = op switch { CmpOp.GtUn => CmpOp.Gt, CmpOp.GeUn => CmpOp.Ge, CmpOp.LtUn => CmpOp.Lt, _ => CmpOp.Le };
        }
        bool? r = op switch
        {
            CmpOp.Lt => ah < bl ? true : al >= bh ? false : null,
            CmpOp.Le => ah <= bl ? true : al > bh ? false : null,
            CmpOp.Gt => al > bh ? true : ah <= bl ? false : null,
            CmpOp.Ge => al >= bh ? true : ah < bl ? false : null,
            CmpOp.Eq => ah < bl || bh < al ? false : null,
            CmpOp.Ne => ah < bl || bh < al ? true : null,
            _ => null,
        };
        return r is bool v ? Val.Of(v ? 1 : 0) : Val.Bottom;
    }

    static Val Cmp(FNode n, Val a, Val b)
    {
        if (a.State == Val.S.Top || b.State == Val.S.Top) return Val.Top;
        var op = (CmpOp)n.Sub;
        var k = n.Arg(0).Kind;
        var k1 = n.Arg(1).Kind;
        if (k == VK.Ref || k1 == VK.Ref)
        {
            // references: null against null or against one known not null
            bool aNull = a.Equals(Val.Null), bNull = b.Equals(Val.Null);
            bool aNon = a.State == Val.S.NonNull, bNon = b.State == Val.S.NonNull;
            if (!(aNull && (bNull || bNon) || bNull && aNon)) return Val.Bottom;
            bool eq = aNull && bNull;
            // (cgt.un / clt.un: a non-null reference is above null)
            return op switch
            {
                CmpOp.Eq => Val.Of(eq ? 1 : 0), CmpOp.Ne => Val.Of(eq ? 0 : 1),
                CmpOp.GtUn => Val.Of(aNon && bNull ? 1 : 0), CmpOp.LtUn => Val.Of(aNull && bNon ? 1 : 0),
                _ => Val.Bottom,
            };
        }
        if (k is not (VK.I32 or VK.I64 or VK.Ptr) || k1 is not (VK.I32 or VK.I64 or VK.Ptr)) return Val.Bottom;
        if (!(a.IsConst && b.IsConst) && Is32(k) == Is32(k1) && a.IsInt(out long al, out long ah) && b.IsInt(out long bl, out long bh))
            return CmpRange(op, al, ah, bl, bh);
        if (!a.IsConst || !b.IsConst) return Val.Bottom;
        bool w32 = Is32(k) && Is32(k1);
        long x = a.V, y = b.V;
        ulong ux = w32 ? (uint)x : (ulong)x, uy = w32 ? (uint)y : (ulong)y;
        bool r = op switch
        {
            CmpOp.Eq => x == y, CmpOp.Ne => x != y,
            CmpOp.Gt => x > y, CmpOp.Ge => x >= y, CmpOp.Lt => x < y, CmpOp.Le => x <= y,
            CmpOp.GtUn => ux > uy, CmpOp.GeUn => ux >= uy, CmpOp.LtUn => ux < uy, CmpOp.LeUn => ux <= uy,
            _ => false,
        };
        return Val.Of(r ? 1 : 0);
    }

    static Val Conv(FNode n, Val a)
    {
        if (a.State == Val.S.Top) return Val.Top;
        var from = n.Arg(0).Kind;
        var to = (VK)n.Sub;
        if (a.State == Val.S.Range && from is VK.I32 or VK.I64 or VK.Ptr && to is VK.I32 or VK.I64 or VK.Ptr && !n.Ovf)
        {
            // (a range keeps its values through a conversion whose target holds them all, read as its source reads
            // them: a non-negative range is the same read signed or unsigned)
            int tbits = to == VK.I64 ? 64 : to == VK.Ptr ? 32 : n.Small switch { 1 => 8, 2 => 16, _ => 32 };
            long tlo = n.Unsigned ? 0 : tbits == 64 ? long.MinValue : -(1L << (tbits - 1));
            long thi = tbits == 64 ? long.MaxValue : n.Unsigned ? (1L << tbits) - 1 : (1L << (tbits - 1)) - 1;
            if (to != VK.I64 && thi > int.MaxValue) thi = int.MaxValue;
            bool read = n.I != 1 || a.V >= 0;
            return read && a.V >= tlo && a.Hi <= thi ? a : Val.Bottom;
        }
        if (!a.IsConst || from is not (VK.I32 or VK.I64 or VK.Ptr) || to is not (VK.I32 or VK.I64 or VK.Ptr)) return Val.Bottom;
        bool fromUn = n.I == 1;
        long s = a.V;
        int bits = to == VK.I64 ? 64 : to == VK.Ptr ? 32 : n.Small switch { 1 => 8, 2 => 16, _ => 32 };
        if (n.Ovf)
        {
            // the source as its signedness reads it, against the target's range
            Int128 v = Is32(from) ? (fromUn ? (Int128)(uint)s : (int)s) : (fromUn ? (Int128)(ulong)s : s);
            Int128 lo = n.Unsigned ? 0 : -((Int128)1 << (bits - 1));
            Int128 hi = n.Unsigned ? ((Int128)1 << bits) - 1 : ((Int128)1 << (bits - 1)) - 1;
            if (v < lo || v > hi) return Val.Bottom;
            return Val.Of(to == VK.I64 ? (long)v : (int)(long)v);
        }
        long r;
        if (to == VK.I64) r = Is32(from) ? (n.Unsigned ? (long)(uint)s : (int)s) : s;
        else r = bits switch
        {
            8 => n.Unsigned ? (byte)s : (sbyte)s,
            16 => n.Unsigned ? (ushort)s : (short)s,
            _ => (int)s,
        };
        return Val.Of(r);
    }
}
