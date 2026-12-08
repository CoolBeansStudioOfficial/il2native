#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Plugins;

// The closed-form solver (SPEC 11.1's "closed forms of loop-carried values"), re-derived on the IR: a per-tick method's
// body executed symbolically over SSA, as if called n times with the same arguments. Every field it writes (of `this`,
// or static) is a state variable; every value is an affine function of the state at the tick's start, x' = A x + b,
// with coefficients that are polynomials in invariants (constants, parameters, fields it only reads, expressions of
// those). A branch on the state, and Math.Min, Max, Clamp and Abs of it, make pieces with guards. For each guard, how
// its two sides move from tick to tick under its piece (a fixed step: it flips at a tick computed in closed form). Loop
// rules (LoopRules) are the loop-carried SSA values of natural loops with an affine update.

public enum SolverAtomKind { Parameter, Member, Expression }

/// <summary>An invariant a coefficient is made of: a parameter of the per-tick method, a field it does not write, or an
/// expression of those. <see cref="Code"/> computes it in C#, in terms of the generated Advance's parameters
/// (<c>self</c> for <c>this</c>).</summary>
public sealed class SolverAtom
{
    internal SolverAtom(int id, SolverAtomKind kind, TypeDesc type, string code, Node? node) { Id = id; Kind = kind; Type = type; Code = code; Node = node; }
    internal int Id { get; }
    public SolverAtomKind Kind { get; }
    public TypeDesc Type { get; }
    public string Code { get; }
    public Node? Node { get; }
    public override string ToString() => Code;
}

/// <summary>A polynomial in the invariants with integer (wrapping) or floating-point coefficients.</summary>
public sealed class SolverTerm
{
    internal readonly SortedDictionary<string, (long I, double F, SolverAtom[] Factors)> M = new(StringComparer.Ordinal);
    public bool IsFloat { get; }
    internal SolverTerm(bool isFloat) { IsFloat = isFloat; }
    public bool IsZero => M.Count == 0;
    public bool IsConstant => M.Count == 0 || M.Count == 1 && M.ContainsKey("");
    public long IntegerValue => M.TryGetValue("", out var v) ? v.I : 0;
    public double Value => M.TryGetValue("", out var v) ? v.F : 0;

    internal static SolverTerm Const(bool f, long i, double d)
    {
        var t = new SolverTerm(f);
        if (f ? d != 0 : i != 0) t.M[""] = (i, d, []);
        return t;
    }
    internal static SolverTerm Atom(bool f, SolverAtom a) { var t = new SolverTerm(f); t.M[a.Id.ToString(CultureInfo.InvariantCulture)] = (1, 1, [a]); return t; }

    internal SolverTerm Add(SolverTerm o, int sign = 1)
    {
        var r = new SolverTerm(IsFloat);
        foreach (var kv in M) r.M[kv.Key] = kv.Value;
        foreach (var (k, v) in o.M)
        {
            var (i, d, fs) = r.M.TryGetValue(k, out var e) ? e : (0, 0.0, v.Factors);
            i = unchecked(i + sign * v.I); d += sign * v.F;
            if (IsFloat ? d == 0 : i == 0) r.M.Remove(k); else r.M[k] = (i, d, fs);
        }
        return r;
    }

    internal SolverTerm Mul(SolverTerm o)
    {
        var r = new SolverTerm(IsFloat);
        foreach (var (_, a) in M)
            foreach (var (_, b) in o.M)
            {
                var fs = a.Factors.Concat(b.Factors).OrderBy(x => x.Id).ToArray();
                var key = string.Join("*", fs.Select(x => x.Id.ToString(CultureInfo.InvariantCulture)));
                var (i, d, _) = r.M.TryGetValue(key, out var e) ? e : (0, 0.0, fs);
                i = unchecked(i + a.I * b.I); d += a.F * b.F;
                if (IsFloat ? d == 0 : i == 0) r.M.Remove(key); else r.M[key] = (i, d, fs);
            }
        return r;
    }

    /// <summary>C# that computes it (long arithmetic, unchecked; double for a floating-point term).</summary>
    internal string Code(Func<SolverAtom, string> atom)
    {
        if (M.Count == 0) return IsFloat ? "0.0" : "0L";
        var parts = M.Values.Select(v =>
        {
            var c = IsFloat ? v.F.ToString("R", CultureInfo.InvariantCulture) + (v.F.ToString("R", CultureInfo.InvariantCulture).Contains('.') || v.F.ToString("R", CultureInfo.InvariantCulture).Contains('E') ? "" : ".0") : v.I.ToString(CultureInfo.InvariantCulture) + "L";
            return v.Factors.Length == 0 ? "(" + c + ")" : "(" + c + "*" + string.Join("*", v.Factors.Select(atom)) + ")";
        });
        return "unchecked(" + string.Join(" + ", parts) + ")";
    }

    public override string ToString()
    {
        if (M.Count == 0) return "0";
        var sb = new StringBuilder();
        foreach (var v in M.Values)
        {
            string c = IsFloat ? v.F.ToString("R", CultureInfo.InvariantCulture) : v.I.ToString(CultureInfo.InvariantCulture);
            bool neg = c.StartsWith('-');
            if (neg) c = c[1..];
            sb.Append(sb.Length == 0 ? (neg ? "-" : "") : neg ? " - " : " + ");
            if (v.Factors.Length == 0) sb.Append(c);
            else { if (c != "1") sb.Append(c).Append('*'); sb.Append(string.Join("*", v.Factors.Select(a => a.ToString()))); }
        }
        return sb.ToString();
    }
}

/// <summary>A state variable: a field the per-tick method writes.</summary>
public sealed record SolverVariable(FieldDesc Field, TypeDesc Type, int Index, string Code)
{
    public bool IsInteger => Type.Category is TypeFlags.Int32 or TypeFlags.Int64 or TypeFlags.UInt32 or TypeFlags.UInt64 or TypeFlags.Int16 or TypeFlags.UInt16 or TypeFlags.Byte or TypeFlags.SByte or TypeFlags.Char or TypeFlags.Boolean;
    public bool Is32 => Type.Category is not (TypeFlags.Int64 or TypeFlags.UInt64 or TypeFlags.Double);
    public override string ToString() => Code;
}

/// <summary>An affine function of the state at a tick's start: Σ Coefficients[j]·x[j] + Constant.</summary>
public sealed class SolverAffine
{
    internal SolverAffine(SolverTerm[] c, SolverTerm k) { Coefficients = c; Constant = k; }
    public IReadOnlyList<SolverTerm> Coefficients { get; }
    public SolverTerm Constant { get; }
    internal bool IsFloat => Constant.IsFloat;
    public bool IsInvariant => Coefficients.All(c => c.IsZero);
    internal static SolverAffine Of(int vars, SolverTerm k) => new(Enumerable.Range(0, vars).Select(_ => new SolverTerm(k.IsFloat)).ToArray(), k);
    internal static SolverAffine Var(int vars, int j, bool f)
    {
        var c = Enumerable.Range(0, vars).Select(i => i == j ? SolverTerm.Const(f, 1, 1) : new SolverTerm(f)).ToArray();
        return new SolverAffine(c, new SolverTerm(f));
    }
    internal SolverAffine Add(SolverAffine o, int sign = 1) => new(Coefficients.Zip(o.Coefficients, (a, b) => a.Add(b, sign)).ToArray(), Constant.Add(o.Constant, sign));
    internal SolverAffine Scale(SolverTerm t) => new(Coefficients.Select(c => c.Mul(t)).ToArray(), Constant.Mul(t));
    internal SolverAffine AsFloat(bool f) => f == IsFloat ? this : new(Coefficients.Select(c => Convert(c, f)).ToArray(), Convert(Constant, f));
    static SolverTerm Convert(SolverTerm t, bool f)
    {
        var r = new SolverTerm(f);
        foreach (var (k, v) in t.M) r.M[k] = f ? (v.I, v.I, v.Factors) : ((long)v.F, v.F, v.Factors);
        return r;
    }
    /// <summary>This function of the state after a map: f(A x + b).</summary>
    internal SolverAffine Compose(IReadOnlyList<SolverAffine> rows)
    {
        var r = Of(Coefficients.Count, Constant);
        for (int j = 0; j < Coefficients.Count; j++) if (!Coefficients[j].IsZero) r = r.Add(rows[j].AsFloat(IsFloat).Scale(Coefficients[j]));
        return r;
    }
    internal string Text(IReadOnlyList<SolverVariable> vars)
    {
        var parts = new List<string>();
        for (int j = 0; j < Coefficients.Count; j++)
        {
            var c = Coefficients[j];
            if (c.IsZero) continue;
            var s = c.ToString();
            parts.Add(s == "1" ? vars[j].Code : s == "-1" ? "-" + vars[j].Code : (c.M.Count > 1 ? "(" + s + ")" : s) + "*" + vars[j].Code);
        }
        if (!Constant.IsZero || parts.Count == 0) parts.Add(Constant.ToString());
        return string.Join(" + ", parts).Replace("+ -", "- ");
    }
}

/// <summary>A condition a piece applies under: <c>Left Comparison Right</c> on the state at a tick's start evaluated to
/// <see cref="WhenTrue"/>, or a condition of invariants alone (<see cref="Invariant"/>).</summary>
public sealed class SolverGuard
{
    public required Node Test { get; init; }
    public required bool WhenTrue { get; init; }
    public CmpOp Comparison { get; init; }
    public SolverAffine? Left { get; init; }
    public SolverAffine? Right { get; init; }
    public SolverAtom? Invariant { get; init; }
    /// <summary>The compared values' width: 32 or 64 bits, or 0 for floating point.</summary>
    public int Width { get; init; }
    internal string Text(IReadOnlyList<SolverVariable> v) => (WhenTrue ? "" : "!") + (Invariant != null ? "(" + Invariant.Code + ")" : $"({Left!.Text(v)} {Op(Comparison)} {Right!.Text(v)})");
    internal static string Op(CmpOp c) => c switch
    {
        CmpOp.Eq => "==", CmpOp.Ne => "!=", CmpOp.Gt or CmpOp.GtUn => ">", CmpOp.Ge or CmpOp.GeUn => ">=", CmpOp.Lt or CmpOp.LtUn => "<", _ => "<=",
    };
}

public enum SolverFlipKind { Never, Steps }

/// <summary>When a guard of a piece flips while that piece applies: its sides move by <see cref="LeftStep"/> and
/// <see cref="RightStep"/> each tick.</summary>
public sealed record SolverFlip(SolverGuard Guard, SolverFlipKind Kind, SolverTerm? LeftStep, SolverTerm? RightStep);

/// <summary>One piece: while all its guards hold, a tick maps the state x to A x + b.</summary>
public sealed class SolverPiece
{
    public required IReadOnlyList<SolverGuard> Guards { get; init; }
    public required IReadOnlyList<SolverAffine> Rows { get; init; }
    public required IReadOnlyList<SolverFlip> Flips { get; init; }
}

/// <summary>The closed form of a per-tick method (PluginContext.Solve). Not <see cref="Solved"/>: <see cref="Reason"/>
/// says why, at <see cref="ReasonAt"/>. <see cref="Exact"/>: every variable and guard is an integer one, so the
/// generated Advance gives exactly the state running the ticks gives (wrapping included); else it is approximate
/// (floating point), for a display or a prediction, not a simulation.</summary>
public sealed class ClosedForm
{
    public required MethodDesc Method { get; init; }
    public bool Solved { get; init; }
    public string? Reason { get; init; }
    public Node? ReasonAt { get; init; }
    public bool Exact { get; init; }
    public IReadOnlyList<SolverVariable> Variables { get; init; } = [];
    public IReadOnlyList<SolverPiece> Pieces { get; init; } = [];
    public IReadOnlyList<SolverAtom> Invariants { get; init; } = [];
    /// <summary>The generated Advance's parameters before n, as C# ("Arena.Spawner self", "int dtMs").</summary>
    public IReadOnlyList<string> Parameters { get; init; } = [];
    internal Func<string, string>? Generate;

    /// <summary>C# for a static class <paramref name="className"/> with <c>public static void Advance(..., long n)</c>:
    /// the state after n more ticks, as calling the per-tick method n times with the same arguments does; each stretch
    /// in one piece in time logarithmic in its length. A plugin adds it with AddSource. Null when not solved.</summary>
    public string? GenerateAdvance(string className = "ClosedFormAdvance") => Generate?.Invoke(className);

    public override string ToString() => Solved
        ? (Exact ? "exact" : "approximate") + ": " + string.Join(" | ", Pieces.Select(p => (p.Guards.Count == 0 ? "always" : string.Join(" && ", p.Guards.Select(g => g.Text(Variables))))
            + ": " + string.Join("; ", p.Rows.Select((r, i) => Variables[i].Code + "' = " + r.Text(Variables)))))
        : "not solved: " + Reason;
}

public sealed partial class PluginContext
{
    /// <summary>The closed form of a per-tick method (an instance or static method of the program with an acyclic
    /// body): see <see cref="ClosedForm"/>.</summary>
    public ClosedForm Solve(MethodDesc tick) => new TickSolver(this, tick).Run();

    /// <summary>The loop-carried SSA values of a method's natural loops whose update is affine with loop-invariant
    /// factor and step: induction variables (i += 1, x *= 2, x = 2*x + 3).</summary>
    public IReadOnlyList<LoopRule> LoopRules(MethodDesc m)
    {
        var g = ControlFlowOf(m);
        if (g == null) return [];
        var r = new List<LoopRule>();
        foreach (var loop in g.Loops)
            foreach (var phi in loop.Header.Phis)
            {
                if (phi.Kind is not (VK.I32 or VK.I64 or VK.F32 or VK.F64)) continue;
                // (the value from inside the loop: one latch, and every other incoming value from outside it)
                var inside = loop.Header.Preds.Select((p, i) => (p, i)).Where(x => loop.Blocks.Contains(x.p)).ToList();
                if (inside.Count != 1) continue;
                var next = phi.A[inside[0].i];
                bool Invariant(Node x) => !loop.Contains(x) || x.Op == Opc.Const;
                Node? factor = null, step = null; int sign = 1; UpdateKind kind;
                if (next.Op == Opc.Bin && (BinOp)next.Sub is BinOp.Add or BinOp.Sub && next.A[0] == phi && Invariant(next.A[1])) { step = next.A[1]; sign = (BinOp)next.Sub == BinOp.Sub ? -1 : 1; kind = UpdateKind.Add; }
                else if (next.Op == Opc.Bin && (BinOp)next.Sub == BinOp.Add && next.A[1] == phi && Invariant(next.A[0])) { step = next.A[0]; kind = UpdateKind.Add; }
                else if (next.Op == Opc.Bin && (BinOp)next.Sub == BinOp.Mul && (next.A[0] == phi && Invariant(next.A[1]) || next.A[1] == phi && Invariant(next.A[0]))) { factor = next.A[0] == phi ? next.A[1] : next.A[0]; kind = UpdateKind.Multiply; }
                else if (next.Op == Opc.Bin && (BinOp)next.Sub is BinOp.Add or BinOp.Sub && next.A[0] is { Op: Opc.Bin } mul && (BinOp)mul.Sub == BinOp.Mul && Invariant(next.A[1])
                         && (mul.A[0] == phi && Invariant(mul.A[1]) || mul.A[1] == phi && Invariant(mul.A[0])))
                { factor = mul.A[0] == phi ? mul.A[1] : mul.A[0]; step = next.A[1]; sign = (BinOp)next.Sub == BinOp.Sub ? -1 : 1; kind = UpdateKind.Affine; }
                else continue;
                string name = Sources.StoredLocalName(m, next) ?? "v" + phi.Id;
                string F(Node? x) => x == null ? "1" : ExpressionText(m, x);
                var formula = kind switch
                {
                    UpdateKind.Add => $"{name}(n) = {name}(0) {(sign < 0 ? "-" : "+")} n * {F(step)}",
                    UpdateKind.Multiply => $"{name}(n) = {name}(0) * ({F(factor)})^n",
                    _ => $"{name}(n) = a^n * {name}(0) + b * (a^n - 1) / (a - 1), a = {F(factor)}, b = {(sign < 0 ? "-" : "")}{F(step)}",
                };
                r.Add(new LoopRule(phi, loop, kind, factor, step, sign, formula));
            }
        return r;
    }

    /// <summary>The symbolic execution of one per-tick method.</summary>
    sealed class TickSolver(PluginContext c, MethodDesc m)
    {
        sealed class NotSolved(string why, Node? at) : Exception(why) { public Node? At = at; }

        // a symbolic value: an affine function of the state, or a comparison of two (a condition)
        /// <summary>A value of the path: a number (Lin), or a condition (L Cmp R; Neg: its negation, which a Debug build's `ceq 0` of a
        /// materialized condition makes).</summary>
        sealed record Sym(SolverAffine? Lin, CmpOp Cmp = 0, SolverAffine? L = null, SolverAffine? R = null, Node? Test = null, int Width = 32, bool Neg = false)
        {
            public bool IsCond => L != null;
        }

        readonly List<SolverVariable> _vars = [];
        readonly Dictionary<FieldDesc, int> _varOf = new();
        readonly List<SolverAtom> _atoms = [];
        readonly Dictionary<string, SolverAtom> _atomByCode = new();
        readonly List<string> _params = [];
        Body _body = null!;
        bool _exact = true;

        // the decisions of the path being run: at each fork, which way (re-run from the start for each vector)
        List<int> _decisions = [];
        int _at;
        int _forkWays;

        public ClosedForm Run()
        {
            try { return Solve(); }
            catch (NotSolved e) { return new ClosedForm { Method = m, Solved = false, Reason = e.Message, ReasonAt = e.At }; }
        }

        bool Instance => !m.Signature.IsStatic;

        ClosedForm Solve()
        {
            if (c.BodyOf(m) is not { } body) throw new NotSolved("the method has no body (no IL, or not reachable)", null);
            _body = body;
            var g = c.ControlFlowOf(m)!;
            if (g.Loops.Count > 0) throw new NotSolved("the per-tick method has a loop (LoopRules gives its loop-carried values)", g.Loops[0].Header.Code.FirstOrDefault());
            if (body.Regions.Any(r => r.Kind != RegionKind.Root)) throw new NotSolved("the per-tick method has exception regions", null);
            if (Instance && m.OwningType.IsValueType) _params.Add("ref " + TypeName(m.OwningType) + " self");
            else if (Instance) _params.Add(TypeName(m.OwningType) + " self");
            for (int i = 0; i < m.Signature.Length; i++) _params.Add(TypeName(m.Signature[i]) + " " + Ident(Sources.ParameterName(m, i + (Instance ? 1 : 0))));
            // the state: every field written (of this, or static)
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                    if (n.Op == Opc.StFld && IsSelf(n.A[0]) || n.Op == Opc.StSFld)
                    {
                        var f = (FieldDesc)n.X!;
                        if (_varOf.ContainsKey(f)) continue;
                        if (f.FieldType.Category is not (TypeFlags.Int32 or TypeFlags.Int64 or TypeFlags.Single or TypeFlags.Double))
                            throw new NotSolved($"{MemberName(f)} is a {TypeName(f.FieldType)} (int, long, float and double are solved)", n);
                        _varOf[f] = _vars.Count;
                        _vars.Add(new SolverVariable(f, f.FieldType, _vars.Count, FieldCode(f)));
                        if (f.FieldType.Category is TypeFlags.Single or TypeFlags.Double) _exact = false;
                    }
                    else if (n.Op is Opc.StFld or Opc.StElem or Opc.StInd or Opc.CpBlk or Opc.InitBlk or Opc.InitObj)
                        throw new NotSolved($"a write of another object's memory ({n.Op})", n);
            if (_vars.Count == 0) throw new NotSolved("the method writes no field of its own or static one", null);
            // every path, one piece each
            var pieces = new List<SolverPiece>();
            var todo = new Stack<List<int>>();
            todo.Push([]);
            while (todo.Count > 0)
            {
                _decisions = todo.Pop();
                _at = 0; _forkWays = 0;
                var result = Exec(out var guards, out var rows);
                if (!result)
                {
                    // (a fork beyond the decisions given: each way a vector of its own)
                    for (int w = _forkWays - 1; w >= 0; w--) todo.Push([.. _decisions, w]);
                    continue;
                }
                pieces.Add(Piece(guards!, rows!));
                if (pieces.Count > 64) throw new NotSolved("more than 64 pieces", null);
            }
            var cf = new ClosedForm { Method = m, Solved = true, Exact = _exact, Variables = _vars, Pieces = pieces, Invariants = _atoms, Parameters = _params };
            cf.Generate = cls => Generate(cls, cf);
            return cf;
        }

        bool IsSelf(Node n) => Instance && n.Op == Opc.Arg && n.I == 0;

        string FieldCode(FieldDesc f) => f.IsStatic ? TypeName(f.OwningType) + "." + Ident(f.GetName()) : "self." + Ident(f.GetName());

        static string Ident(string s) => Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(s) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None ? "@" + s : s;

        static bool IsFloatType(TypeDesc t) => t.Category is TypeFlags.Single or TypeFlags.Double;

        SolverAtom Atom(SolverAtomKind kind, TypeDesc type, string code, Node? node)
        {
            if (_atomByCode.TryGetValue(code, out var a)) return a;
            a = new SolverAtom(_atoms.Count, kind, type, code, node);
            _atoms.Add(a); _atomByCode[code] = a;
            return a;
        }

        SolverAffine Const(bool f, long i, double d) => SolverAffine.Of(_vars.Count, SolverTerm.Const(f, i, d));
        SolverAffine AtomLin(SolverAtom a) => SolverAffine.Of(_vars.Count, SolverTerm.Atom(IsFloatType(a.Type), a));

        int Fork(int ways)
        {
            if (_at < _decisions.Count) return _decisions[_at++];
            _forkWays = ways;
            throw new ForkNeeded();
        }

        sealed class ForkNeeded : Exception;

        /// <summary>Runs one path (the decisions given); false when it needs a decision more (_forkWays).</summary>
        bool Exec(out List<SolverGuard>? guards, out SolverAffine[]? rows)
        {
            guards = null; rows = null;
            var env = new Dictionary<Node, Sym>();
            var state = _vars.Select(v => SolverAffine.Var(_vars.Count, v.Index, IsFloatType(v.Type))).ToArray();
            var gs = new List<SolverGuard>();
            var vars = new Dictionary<long, Sym>();
            try
            {
                Block b = _body.Blocks[0];
                Block? from = null;
                for (int steps = 0; ; steps++)
                {
                    if (steps > 10000) throw new NotSolved("the path does not end", null);
                    foreach (var phi in b.Phis) env[phi] = env[phi.A[b.Preds.IndexOf(from!)]];
                    foreach (var n in b.Code)
                    {
                        switch (n.Op)
                        {
                            case Opc.Br: from = b; b = b.Succs[0]; goto next;
                            case Opc.BrIf:
                            {
                                var t = env[n.A[0]];
                                var cond = t.IsCond ? t : new Sym(null, CmpOp.Ne, t.Lin!, Const(t.Lin!.IsFloat, 0, 0), n.A[0], 32);
                                int way = Fork(2);
                                gs.Add(Guard(cond, n.A[0], way == 0));
                                from = b; b = b.Succs[way]; goto next;
                            }
                            case Opc.Ret: rows = state; guards = gs; return true;
                            case Opc.Switch: throw new NotSolved("a switch", n);
                            case Opc.Throw or Opc.Rethrow or Opc.Unreachable: throw new NotSolved("the tick can throw here", n);
                            case Opc.StFld: state[_varOf[(FieldDesc)n.X!]] = Value(env, n.A[1], ((FieldDesc)n.X!).FieldType, n); break;
                            case Opc.StSFld: state[_varOf[(FieldDesc)n.X!]] = Value(env, n.A[0], ((FieldDesc)n.X!).FieldType, n); break;
                            case Opc.VarSt: vars[n.I] = env[n.A[0]]; break;
                            case Opc.VarLd: env[n] = vars.TryGetValue(n.I, out var vv) ? vv : throw new NotSolved("a variable read before it is written", n); break;
                            default:
                                if (!n.HasValue) { if (n.Op is Opc.Retain or Opc.Release) break; throw new NotSolved($"{n.Op} is not solved", n); }
                                env[n] = Eval(env, state, n, gs);
                                break;
                        }
                    }
                    throw new NotSolved("a block without a terminator", null);
                next:;
                }
            }
            catch (ForkNeeded) { return false; }
        }

        SolverAffine Value(Dictionary<Node, Sym> env, Node v, TypeDesc type, Node at)
        {
            var s = env[v];
            if (s.IsCond) throw new NotSolved("a condition stored as a value", at);
            return s.Lin!.AsFloat(IsFloatType(type));
        }

        SolverGuard Guard(Sym cond, Node test, bool whenTrue)
        {
            if (cond.L!.IsInvariant && cond.R!.IsInvariant)
            {
                var code = c.ExpressionText(m, test, Rename);
                return new SolverGuard { Test = test, WhenTrue = whenTrue, Invariant = Atom(SolverAtomKind.Expression, c._ctx.GetWellKnownType(WellKnownType.Boolean), "(" + code + ")", test), Width = cond.Width };
            }
            if (cond.Width == 0) _exact = false;
            return new SolverGuard { Test = test, WhenTrue = whenTrue ^ cond.Neg, Comparison = cond.Cmp, Left = cond.L, Right = cond.R, Width = cond.Width };
        }

        /// <summary>The C# of an invariant node: parameters by name, `this` as self, fields of this as self.f.</summary>
        string? Rename(Node n)
        {
            if (n.Op == Opc.Arg) return IsSelf(n) ? "self" : Ident(Sources.ParameterName(m, (int)n.I));
            if (n.Op == Opc.LdFld && IsSelf(n.A[0])) return "self." + Ident(((FieldDesc)n.X!).GetName());
            if (n.Op == Opc.LdSFld) return TypeName(((FieldDesc)n.X!).OwningType) + "." + Ident(((FieldDesc)n.X!).GetName());
            return null;
        }

        Sym Eval(Dictionary<Node, Sym> env, SolverAffine[] state, Node n, List<SolverGuard> gs)
        {
            SolverAffine L(int i) => env[n.A[i]] is { IsCond: false } s ? s.Lin! : throw new NotSolved("a condition used as a number", n);
            bool isF = n.Kind is VK.F32 or VK.F64;
            switch (n.Op)
            {
                case Opc.Const: return new Sym(Const(isF, n.I, isF ? n.D : n.I));
                case Opc.Arg:
                    if (IsSelf(n)) return new Sym(Const(false, 0, 0));
                    return new Sym(AtomLin(Atom(SolverAtomKind.Parameter, n.Type!, Ident(Sources.ParameterName(m, (int)n.I)), n)));
                case Opc.LdFld when IsSelf(n.A[0]) || n.A[0].Op == Opc.Arg && n.A[0].I == 0 && Instance:
                case Opc.LdSFld:
                {
                    var f = (FieldDesc)n.X!;
                    if (_varOf.TryGetValue(f, out int j)) return new Sym(state[j]);
                    if (Kinds.Of(f.FieldType) is not (VK.I32 or VK.I64 or VK.F32 or VK.F64)) throw new NotSolved($"{MemberName(f)} is not a number", n);
                    return new Sym(AtomLin(Atom(SolverAtomKind.Member, f.FieldType, FieldCode(f), n)));
                }
                case Opc.LdFld: throw new NotSolved("a field of another object (" + MemberName((FieldDesc)n.X!) + ")", n);
                case Opc.Bin:
                {
                    var op = (BinOp)n.Sub;
                    if (n.Ovf) throw new NotSolved("checked arithmetic (it can throw)", n);
                    var a = L(0); var b = L(1);
                    switch (op)
                    {
                        case BinOp.Add: return new Sym(a.Add(b));
                        case BinOp.Sub: return new Sym(a.Add(b, -1));
                        case BinOp.Mul:
                            if (a.IsInvariant) return new Sym(b.Scale(a.Constant));
                            if (b.IsInvariant) return new Sym(a.Scale(b.Constant));
                            throw new NotSolved("a product of two state values", n);
                        default:
                            if (a.IsInvariant && b.IsInvariant) return Invariant(n);
                            throw new NotSolved($"{op} of a state value", n);
                    }
                }
                case Opc.Un:
                    if ((UnOp)n.Sub == UnOp.Neg) return new Sym(Const(isF, 0, 0).Add(L(0), -1));
                    return L(0).IsInvariant ? Invariant(n) : throw new NotSolved("~ of a state value", n);
                case Opc.Conv:
                {
                    var a = L(0);
                    var to = (VK)n.Sub;
                    var from = n.A[0].Kind;
                    if (to == from && n.Small == 0 && !n.Ovf) return new Sym(a);
                    if (to is VK.F32 or VK.F64 && from is VK.F32 or VK.F64) { _exact = false; return new Sym(a); }
                    if (a.IsInvariant) return Invariant(n);
                    if (to == VK.I64 && from == VK.I32 && !n.Ovf && n.Small == 0) { _exact = false; return new Sym(a); }
                    throw new NotSolved($"a conversion of a state value ({from} to {to})", n);
                }
                case Opc.Cmp:
                {
                    // (a condition compared with 0 or 1: the compiler's `ceq`/`cgt.un` of a bool a Debug build materializes and tests,
                    // `b == false`, `b != 0`, `(x > y) == true`: the condition itself or its negation)
                    if (CondTest(env, n) is { } derived) return derived;
                    var a = L(0); var b = L(1);
                    int width = n.A[0].Kind switch { VK.I64 => 64, VK.F32 or VK.F64 => 0, _ => 32 };
                    return new Sym(null, (CmpOp)n.Sub, a.AsFloat(width == 0), b.AsFloat(width == 0), n, width);
                }
                case Opc.Call when n.X is MethodDesc callee:
                {
                    var args = n.A.Select((_, i) => L(i)).ToArray();
                    if (args.All(x => x.IsInvariant) && IsPureLibrary(callee)) return Invariant(n);
                    if (callee.OwningType is MetadataType mt && mt.GetName() is "Math" or "MathF" && mt.GetNamespace() == "System")
                    {
                        int w = n.Kind switch { VK.I64 => 64, VK.F32 or VK.F64 => 0, _ => 32 };
                        if (w == 0) _exact = false;
                        SolverGuard G(SolverAffine x, CmpOp op, SolverAffine y, bool when) =>
                            x.IsInvariant && y.IsInvariant ? new SolverGuard { Test = n, WhenTrue = when, Invariant = Atom(SolverAtomKind.Expression, c._ctx.GetWellKnownType(WellKnownType.Boolean), $"({Code(x)} {SolverGuard.Op(op)} {Code(y)})", n), Width = w }
                            : new SolverGuard { Test = n, WhenTrue = when, Comparison = op, Left = x, Right = y, Width = w };
                        switch (callee.GetName())
                        {
                            case "Min" when args.Length == 2:
                            { // (Math.Min(a, b): a <= b ? a : b)
                                int way = Fork(2);
                                gs.Add(G(args[0], CmpOp.Le, args[1], way == 0));
                                return new Sym(way == 0 ? args[0] : args[1]);
                            }
                            case "Max" when args.Length == 2:
                            {
                                int way = Fork(2);
                                gs.Add(G(args[0], CmpOp.Ge, args[1], way == 0));
                                return new Sym(way == 0 ? args[0] : args[1]);
                            }
                            case "Clamp" when args.Length == 3:
                            { // (Math.Clamp: throws when min > max; value < min: min; value > max: max; else value)
                                int way = Fork(3);
                                gs.Add(G(args[1], CmpOp.Le, args[2], true));
                                if (way == 0) { gs.Add(G(args[0], CmpOp.Lt, args[1], true)); return new Sym(args[1]); }
                                gs.Add(G(args[0], CmpOp.Lt, args[1], false));
                                gs.Add(G(args[0], CmpOp.Gt, args[2], way == 1));
                                return new Sym(way == 1 ? args[2] : args[0]);
                            }
                            case "Abs" when args.Length == 1 && w == 0:
                            {
                                int way = Fork(2);
                                gs.Add(G(args[0], CmpOp.Lt, Const(true, 0, 0), way == 0));
                                return new Sym(way == 0 ? Const(true, 0, 0).Add(args[0], -1) : args[0]);
                            }
                        }
                    }
                    throw new NotSolved("a call of " + MethodName(callee) + " (pure functions of invariants and Math.Min, Max, Clamp and Abs are solved)", n);
                }
                default: throw new NotSolved($"{n.Op} is not solved", n);
            }
        }

        /// <summary>Cmp of a condition and a constant 0 or 1 (Eq, Ne; Gt/GtUn against 0 is `!= 0`): the condition or its negation; else null.</summary>
        Sym? CondTest(Dictionary<Node, Sym> env, Node n)
        {
            var c = (CmpOp)n.Sub;
            for (int side = 0; side < 2; side++)
            {
                if (env[n.A[side]] is not { IsCond: true } cs || !env.TryGetValue(n.A[1 - side], out var k) || k.IsCond || k.Lin is not { IsInvariant: true } kl) continue;
                if (!kl.Constant.IsConstant) continue;
                long v = kl.Constant.IntegerValue;
                if (v is not (0 or 1)) continue;
                // (the condition as a 0/1 number against v: equal means "is the condition v == 1"; the unsigned > 0 is "!= 0")
                bool? asTrue = c switch
                {
                    CmpOp.Eq => v == 1,
                    CmpOp.Ne => v == 0,
                    CmpOp.GtUn or CmpOp.Gt when side == 0 && v == 0 => true,
                    _ => null,
                };
                if (asTrue is not { } t) continue;
                return t ? cs : cs with { Neg = !cs.Neg };
            }
            return null;
        }

        string Code(SolverAffine a) => a.Constant.Code(x => x.Code);

        Sym Invariant(Node n)
        {
            var code = c.ExpressionText(m, n, Rename);
            return new Sym(AtomLin(Atom(SolverAtomKind.Expression, n.Type ?? KindType(n.Kind), "(" + code + ")", n)));
        }

        TypeDesc KindType(VK k) => c._ctx.GetWellKnownType(k switch { VK.I64 => WellKnownType.Int64, VK.F32 => WellKnownType.Single, VK.F64 => WellKnownType.Double, _ => WellKnownType.Int32 });

        static bool IsPureLibrary(MethodDesc callee) => callee.OwningType is MetadataType t && t.GetNamespace() == "System" && t.GetName() is "Math" or "MathF" && callee.GetName() is not ("Min" or "Max" or "Clamp" or "Abs");

        SolverPiece Piece(List<SolverGuard> guards, SolverAffine[] rows)
        {
            var flips = new List<SolverFlip>();
            foreach (var gd in guards)
            {
                if (gd.Invariant != null) { flips.Add(new SolverFlip(gd, SolverFlipKind.Never, null, null)); continue; }
                var dl = gd.Left!.Compose(rows).Add(gd.Left!, -1);
                var dr = gd.Right!.Compose(rows).Add(gd.Right!, -1);
                if (!dl.IsInvariant || !dr.IsInvariant) throw new NotSolved($"a guard ({gd.Text(_vars)}) does not move by a fixed step under its piece", gd.Test);
                flips.Add(new SolverFlip(gd, dl.Constant.IsZero && dr.Constant.IsZero ? SolverFlipKind.Never : SolverFlipKind.Steps, dl.Constant, dr.Constant));
            }
            return new SolverPiece { Guards = guards, Rows = rows, Flips = flips };
        }

        // ---------------------------------------------------------------- the generated Advance

        string Generate(string cls, ClosedForm cf)
        {
            int d = _vars.Count + 1;
            bool anyFloat = _vars.Any(v => !v.IsInteger) || cf.Pieces.Any(p => p.Guards.Any(g => g.Width == 0));
            var sb = new StringBuilder();
            sb.Append("/// <summary>The closed form of ").Append(MethodName(m)).Append(" (generated by il2native's solver: ").Append(cf.Exact ? "exact" : "approximate").Append(").</summary>\n");
            sb.Append("public static class ").Append(cls).Append("\n{\n");
            sb.Append("    public static void Advance(").Append(string.Join(", ", _params.Append("long n"))).Append(")\n    {\n");
            sb.Append("        if (n <= 0) return;\n");
            // the invariants, once (as the program computes them)
            foreach (var a in _atoms) sb.Append("        var a").Append(a.Id).Append(" = ").Append(a.Code).Append(";\n");
            string Atom(SolverAtom a) => IsFloatType(a.Type) ? "(double)a" + a.Id : a.Type.IsWellKnownType(WellKnownType.Boolean) ? "(a" + a.Id + " ? 1L : 0L)" : "(long)a" + a.Id;
            foreach (var v in _vars) sb.Append("        ").Append(anyFloat ? "double" : "long").Append(" x").Append(v.Index).Append(" = ").Append(v.Code).Append(";\n");
            sb.Append("        var m = new ").Append(anyFloat ? "double" : "long").Append("[").Append(d * d).Append("];\n");
            sb.Append("        while (n > 0)\n        {\n");
            for (int pi = 0; pi < cf.Pieces.Count; pi++)
            {
                var p = cf.Pieces[pi];
                var conds = p.Guards.Select(g => GuardCode(g, Atom)).ToList();
                sb.Append("            if (").Append(conds.Count == 0 ? "true" : string.Join(" && ", conds)).Append(")\n            {\n");
                sb.Append("                long k = n;\n");
                foreach (var f in p.Flips.Where(f => f.Kind == SolverFlipKind.Steps))
                {
                    var g = f.Guard;
                    if (g.Width == 64) { sb.Append("                k = 1;\n"); continue; }
                    string l = Eval(g.Left!, Atom), r = Eval(g.Right!, Atom);
                    string sl = f.LeftStep!.Code(Atom), sr = f.RightStep!.Code(Atom);
                    bool un = g.Comparison is CmpOp.GtUn or CmpOp.GeUn or CmpOp.LtUn or CmpOp.LeUn;
                    if (g.Width == 0)
                        sb.Append($"                k = Flip{(un ? "" : "")}F(k, {l}, {r}, {sl}, {sr}, {(int)Normal(g.Comparison)}, {(g.WhenTrue ? "true" : "false")});\n");
                    else
                        sb.Append($"                k = Flip(k, {(un ? "(long)(uint)(int)" : "(long)(int)")}({l}), {(un ? "(long)(uint)(int)" : "(long)(int)")}({r}), (long)(int)({sl}), (long)(int)({sr}), {(int)Normal(g.Comparison)}, {(g.WhenTrue ? "true" : "false")}, {(un ? "0L, 4294967295L" : "-2147483648L, 2147483647L")});\n");
                }
                // the map, numeric, then its k-th power on the state
                sb.Append("                System.Array.Clear(m, 0, m.Length);\n");
                for (int i = 0; i < _vars.Count; i++)
                {
                    for (int j = 0; j < _vars.Count; j++)
                        if (!p.Rows[i].Coefficients[j].IsZero) sb.Append($"                m[{i * d + j}] = {p.Rows[i].Coefficients[j].Code(Atom)};\n");
                    if (!p.Rows[i].Constant.IsZero) sb.Append($"                m[{i * d + d - 1}] = {p.Rows[i].Constant.Code(Atom)};\n");
                }
                sb.Append($"                m[{d * d - 1}] = 1;\n");
                sb.Append("                Apply(m, ").Append(d).Append(", k").Append(string.Concat(_vars.Select(v => ", ref x" + v.Index))).Append(");\n");
                sb.Append("                n -= k;\n                continue;\n            }\n");
            }
            sb.Append("            throw new System.InvalidOperationException(\"no piece of the closed form applies\");\n        }\n");
            foreach (var v in _vars) sb.Append("        ").Append(v.Code).Append(" = (").Append(TypeName(v.Type)).Append(")x").Append(v.Index).Append(";\n");
            sb.Append("    }\n\n");
            sb.Append(Helpers(anyFloat, _vars.Count));
            sb.Append("}\n");
            return sb.ToString();
        }

        string Eval(SolverAffine a, Func<SolverAtom, string> atom)
        {
            var parts = new List<string> { a.Constant.Code(atom) };
            for (int j = 0; j < a.Coefficients.Count; j++)
                if (!a.Coefficients[j].IsZero) parts.Add("(" + a.Coefficients[j].Code(atom) + ") * " + (a.IsFloat && _vars[j].IsInteger ? "(double)" : "") + "x" + j);
            return "unchecked(" + string.Join(" + ", parts) + ")";
        }

        string GuardCode(SolverGuard g, Func<SolverAtom, string> atom)
        {
            if (g.Invariant != null) return (g.WhenTrue ? "" : "!") + "a" + g.Invariant.Id;
            string l = Eval(g.Left!, atom), r = Eval(g.Right!, atom);
            bool un = g.Comparison is CmpOp.GtUn or CmpOp.GeUn or CmpOp.LtUn or CmpOp.LeUn;
            string cast = g.Width switch { 0 => "", 64 => un ? "(ulong)" : "", _ => un ? "(uint)(int)" : "(int)" };
            var e = $"{cast}({l}) {SolverGuard.Op(g.Comparison)} {cast}({r})";
            return g.WhenTrue ? "(" + e + ")" : "!(" + e + ")";
        }

        static CmpOp Normal(CmpOp c) => c switch { CmpOp.GtUn => CmpOp.Gt, CmpOp.GeUn => CmpOp.Ge, CmpOp.LtUn => CmpOp.Lt, CmpOp.LeUn => CmpOp.Le, _ => c };

        static string Helpers(bool f, int vars)
        {
            var t = f ? "double" : "long";
            var sb = new StringBuilder();
            sb.Append($$"""
                    /// <summary>The state after k applications of the augmented map m (d by d, the last row 0...0 1), by repeated squaring.</summary>
                    static void Apply({{t}}[] m, int d, long k{{string.Concat(Enumerable.Range(0, vars).Select(i => ", ref " + (f ? "double" : "long") + " x" + i))}})
                    {
                        var r = new {{t}}[d * d];
                        for (int i = 0; i < d; i++) r[i * d + i] = 1;
                        var b = new {{t}}[d * d];
                        System.Array.Copy(m, b, d * d);
                        var tmp = new {{t}}[d * d];
                        while (k > 0)
                        {
                            if ((k & 1) != 0) { Mul(r, b, tmp, d); System.Array.Copy(tmp, r, d * d); }
                            k >>= 1;
                            if (k > 0) { Mul(b, b, tmp, d); System.Array.Copy(tmp, b, d * d); }
                        }
                        var x = new {{t}}[d];
                {{string.Concat(Enumerable.Range(0, vars).Select(i => $"        x[{i}] = x{i};\n"))}}        x[d - 1] = 1;
                        var y = new {{t}}[d];
                        for (int i = 0; i < d; i++) { {{t}} s = 0; for (int j = 0; j < d; j++) s = unchecked(s + r[i * d + j] * x[j]); y[i] = s; }
                {{string.Concat(Enumerable.Range(0, vars).Select(i => $"        x{i} = y[{i}];\n"))}}    }

                    static void Mul({{t}}[] a, {{t}}[] b, {{t}}[] o, int d)
                    {
                        for (int i = 0; i < d; i++)
                            for (int j = 0; j < d; j++)
                            {
                                {{t}} s = 0;
                                for (int q = 0; q < d; q++) s = unchecked(s + a[i * d + q] * b[q * d + j]);
                                o[i * d + j] = s;
                            }
                    }

                    /// <summary>How many ticks from now (at most k) a guard L cmp R keeps its truth, its sides moving by sl and sr a tick,
                    /// within the range where the program's arithmetic does not wrap (cmp: 0 ==, 1 !=, 2 >, 4 >=, 6 <, 8 <=).</summary>
                    static long Flip(long k, long l0, long r0, long sl, long sr, int cmp, bool when, long lo, long hi)
                    {
                        k = System.Math.Min(k, Room(l0, sl, lo, hi));
                        k = System.Math.Min(k, Room(r0, sr, lo, hi));
                        long d0 = l0 - r0, ds = sl - sr;
                        if (!when) cmp = cmp switch { 0 => 1, 1 => 0, 2 => 8, 4 => 6, 6 => 4, _ => 2 };
                        if (ds == 0) return k;
                        long t = long.MaxValue;
                        switch (cmp)
                        {
                            case 0: t = 1; break;
                            case 1: if ((-d0) % ds == 0 && (-d0) / ds > 0) t = (-d0) / ds; break;
                            case 2: case 3: if (ds < 0) t = (d0 + (-ds) - 1) / (-ds); break;
                            case 4: case 5: if (ds < 0) t = d0 / (-ds) + 1; break;
                            case 6: case 7: if (ds > 0) t = (-d0 + ds - 1) / ds; break;
                            default: if (ds > 0) t = (-d0) / ds + 1; break;
                        }
                        return System.Math.Max(1, System.Math.Min(k, t));
                    }

                    static long Room(long v, long s, long lo, long hi) => s == 0 ? long.MaxValue : s > 0 ? (hi - v) / s + 1 : (v - lo) / (-s) + 1;

                """);
            if (f)
                sb.Append("""
                        static long FlipF(long k, double l0, double r0, double sl, double sr, int cmp, bool when)
                        {
                            double d0 = l0 - r0, ds = sl - sr;
                            if (ds == 0) return k;
                            bool holds(double x) => cmp switch { 0 => x == 0, 1 => x != 0, 2 or 3 => x > 0, 4 or 5 => x >= 0, 6 or 7 => x < 0, _ => x <= 0 } == when;
                            double t = System.Math.Ceiling(-d0 / ds);
                            if (t < 1 || double.IsNaN(t)) t = 1;
                            long lo = 1, hi = (long)System.Math.Min(k, t + 1);
                            // (the first tick it fails, from the estimate: rounding moves it by one at most)
                            for (long i = System.Math.Max(1, hi - 2); i <= hi; i++) if (!holds(d0 + i * ds)) return System.Math.Max(lo, System.Math.Min(k, i));
                            return k;
                        }

                    """);
            return sb.ToString();
        }
    }
}
