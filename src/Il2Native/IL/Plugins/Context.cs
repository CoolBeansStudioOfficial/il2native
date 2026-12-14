#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using Mem = Il2Native.IL.Memory;

namespace Il2Native.IL.Plugins;

/// <summary>What a plugin pass reads and changes (version 8). The analyses are those of the build's
/// own reach and solve, over the IR the compile imports (each method's body after the constant propagation's facts):
/// a plugin reads them, it does not change them; what it registers is applied to the compile that follows.</summary>
public sealed partial class PluginContext
{
    public const int InterfaceVersion = 8;

    internal readonly Mem.ProgramSolution Solution;
    readonly PluginState _state;
    readonly Types.IlContext _ctx;
    internal readonly Sources Sources;
    /// <summary>IL2NATIVE_PLUGIN_DUMP=name: the IR a plugin is given of the methods whose name contains it, on stderr.</summary>
    static readonly string? s_dump = Environment.GetEnvironmentVariable("IL2NATIVE_PLUGIN_DUMP") is { Length: > 0 } d ? d : null;
    readonly Dictionary<MethodDesc, Body?> _bodies = new();
    readonly Dictionary<MethodDesc, ControlFlow> _graphs = new();
    readonly Dictionary<MethodDesc, DefUse> _defUse = new();
    readonly HashSet<EcmaModule> _program;
    readonly string _plugin;

    internal PluginContext(Mem.ProgramSolution solution, PluginState state, Types.IlContext ctx, MethodDesc entry, IEnumerable<EcmaModule> program, Sources sources, string plugin)
    {
        Solution = solution; _state = state; _ctx = ctx; Entry = entry; Sources = sources; _plugin = plugin;
        _program = program.ToHashSet();
        Threads = new ThreadInfo(this);
    }

    // ------------------------------------------------------------------ the program

    public TypeSystemContext TypeSystem => _ctx;
    /// <summary>The program's entry point.</summary>
    public MethodDesc Entry { get; }
    /// <summary>The program's own modules (the entry's, and any the embedder named): accesses, call sites and unsure
    /// sites are of their methods. The library's methods are in the call graph and the reach, not in these.</summary>
    public IReadOnlyCollection<EcmaModule> ProgramModules => _program;
    public bool IsProgramMethod(MethodDesc m) => m.GetTypicalMethodDefinition() is EcmaMethod em && _program.Contains(em.Module);
    /// <summary>A type of the program's modules by its full name (Namespace.Name, nested types with '+'), or null.</summary>
    public MetadataType? FindType(string fullName)
    {
        foreach (var m in _program)
        {
            var parts = fullName.Split('+');
            int dot = parts[0].LastIndexOf('.');
            var t = m.GetType(System.Text.Encoding.UTF8.GetBytes(dot < 0 ? "" : parts[0][..dot]), System.Text.Encoding.UTF8.GetBytes(parts[0][(dot + 1)..]), throwIfNotFound: false) as MetadataType;
            for (int i = 1; t != null && i < parts.Length; i++) t = t.GetNestedType(System.Text.Encoding.UTF8.GetBytes(parts[i]));
            if (t != null) return t;
        }
        return null;
    }

    /// <summary>Every method the build reaches (from the entry, the exports, dispatch over the constructed types).</summary>
    public IReadOnlyList<MethodDesc> ReachableMethods => _reachable ??= Solution.Methods.Items.ToList();
    List<MethodDesc>? _reachable;
    /// <summary>The reachable methods of the program's own modules.</summary>
    public IReadOnlyList<MethodDesc> ProgramMethods => _programMethods ??= ReachableMethods.Where(IsProgramMethod).ToList();
    List<MethodDesc>? _programMethods;
    public bool IsReachable(MethodDesc m) => Solution.Covers(m);
    /// <summary>The types an object of may be made of (the solve's constructed types).</summary>
    public IReadOnlyList<TypeDesc> ConstructedTypes => Solution.Constructed;

    /// <summary>The program's exports ([UnmanagedCallersOnly(EntryPoint = name)] in its modules) by name.</summary>
    public IReadOnlyDictionary<string, MethodDesc> Exports => _exports ??= ExportsOf(_program);
    Dictionary<string, MethodDesc>? _exports;

    internal static Dictionary<string, MethodDesc> ExportsOf(IEnumerable<EcmaModule> modules)
    {
        var r = new Dictionary<string, MethodDesc>();
        foreach (var module in modules)
            foreach (var t in module.GetAllTypes())
            {
                if (t.HasInstantiation) continue;
                foreach (var m in t.GetMethods())
                    if (m is EcmaMethod em && m.Signature.IsStatic && !m.HasInstantiation
                        && em.GetDecodedCustomAttribute("System.Runtime.InteropServices", "UnmanagedCallersOnlyAttribute") is { } a
                        && a.NamedArguments.FirstOrDefault(x => x.Name == "EntryPoint").Value is string name)
                        r[name] = m;
            }
        return r;
    }

    // ------------------------------------------------------------------ per method: IR, CFG, def-use

    /// <summary>The method's IR as the compile imports it (null without IL: an import, an intrinsic, a substitution).
    /// Its nodes are the ones every other answer here is about; it must not be changed (hooks are registered).
    /// The Node form of the solve's frozen flat body (FlatToNodes, the temporary boundary): the same ids, so the solve's answers by
    /// node id and the hooks' sites are the body lowering lowers.</summary>
    public Body? BodyOf(MethodDesc m)
    {
        if (_bodies.TryGetValue(m, out var b)) return b;
        try { b = Solution.FlatBody(m) is { } f ? FlatToNodes.ToBody(f) : null; } catch { b = null; }
        if (b != null) Index(m, b);
        if (b != null && s_dump != null && m.ToString().Contains(s_dump)) Console.Error.WriteLine($"[plugin IR] {m}{Environment.NewLine}{b.Dump()}");
        return _bodies[m] = b;
    }

    public ControlFlow? ControlFlowOf(MethodDesc m)
    {
        if (_graphs.TryGetValue(m, out var g)) return g;
        if (BodyOf(m) is not { } b) return null;
        return _graphs[m] = new ControlFlow(b);
    }

    public DefUse? DefUseOf(MethodDesc m)
    {
        if (_defUse.TryGetValue(m, out var d)) return d;
        if (BodyOf(m) is not { } b) return null;
        return _defUse[m] = new DefUse(b);
    }

    /// <summary>The conditions an operation runs under in its method (outermost first).</summary>
    public IReadOnlyList<BranchCondition> ConditionsOf(MethodDesc m, Node op) => ControlFlowOf(m)?.ConditionsOf(op.Block) ?? [];

    /// <summary>The method an operation belongs to.</summary>
    public MethodDesc MethodOf(Node op) => _methodOfBody.TryGetValue(op.Block, out var m) ? m : throw new ArgumentException($"{op} is not an operation of a body this context gave");
    readonly Dictionary<Block, MethodDesc> _methodOfBody = new();

    void Index(MethodDesc m, Body b) { foreach (var bl in b.Blocks) _methodOfBody[bl] = m; }

    // ------------------------------------------------------------------ back to IL and source

    /// <summary>The source position of an operation (the sequence point at or before its IL offset), or null (no
    /// PDB, a hidden point, an operation the compiler made).</summary>
    public SourcePosition? PositionOf(MethodDesc m, Node op) => Sources.Position(m, op.ILOffset);
    public SourcePosition? PositionOf(MethodDesc m, int ilOffset) => Sources.Position(m, ilOffset);
    /// <summary>The method's first source position.</summary>
    public SourcePosition? PositionOf(MethodDesc m) => Sources.Position(m, 0);
    public string ParameterName(MethodDesc m, int argIndex) => Sources.ParameterName(m, argIndex);
    /// <summary>An IL local's name in the PDB (in the scope at the IL offset when given), or null.</summary>
    public string? LocalName(MethodDesc m, int localIndex, int ilOffset = -1) => Sources.LocalName(m, localIndex, ilOffset);
    /// <summary>An expression's text in C#'s terms (parameters, members, properties, operators; a value stored in a
    /// named local is the local's name). <paramref name="rename"/> may give any node's text first (`this` as `self`).</summary>
    public string ExpressionText(MethodDesc m, Node n, Func<Node, string?>? rename = null, bool localNames = false) => new ExpressionWriter(Sources, m, rename, localNames).Write(n);

    /// <summary>A branch condition as C# a reader recognizes: the test as the program writes it when the path takes its
    /// true side, else its negation (an integer comparison with the opposite comparison; a call or a member with `!`).
    /// <paramref name="rename"/> may give any node's text first (`this` as `self`).</summary>
    public string ConditionText(BranchCondition b, Func<Node, string?>? rename = null)
    {
        var m = MethodOf(b.Test);
        var t = b.Test;
        if (b.WhenTrue) return ExpressionText(m, t, rename);
        if (t.Op == Opc.Cmp && t.A[0].Kind is not (VK.F32 or VK.F64))
        {
            var flipped = (CmpOp)t.Sub switch
            {
                CmpOp.Eq => CmpOp.Ne, CmpOp.Ne => CmpOp.Eq, CmpOp.Gt => CmpOp.Le, CmpOp.Le => CmpOp.Gt, CmpOp.Ge => CmpOp.Lt, CmpOp.Lt => CmpOp.Ge,
                CmpOp.GtUn => CmpOp.LeUn, CmpOp.LeUn => CmpOp.GtUn, CmpOp.GeUn => CmpOp.LtUn, _ => CmpOp.GeUn,
            };
            var copy = new Node { Op = t.Op, Kind = t.Kind, SType = t.SType, Type = t.Type, A = t.A, X = t.X, I = t.I, D = t.D, Sub = (byte)flipped, Ovf = t.Ovf, Unsigned = t.Unsigned, Small = t.Small, Block = t.Block, Id = t.Id, ILOffset = t.ILOffset };
            return ExpressionText(m, copy, rename);
        }
        var s = ExpressionText(m, t, rename);
        if (s.StartsWith('!') && IsAtom(s[1..])) return s[1..];
        return IsAtom(s) ? "!" + s : "!(" + s + ")";
    }

    // (no operator outside brackets and parentheses: `a.B(c, d)`, `x[i]`, `(a + b)`; not `a + b`)
    static bool IsAtom(string s)
    {
        int depth = 0;
        foreach (var ch in s)
        {
            if (ch is '(' or '[') depth++;
            else if (ch is ')' or ']') depth--;
            else if (depth == 0 && !(char.IsLetterOrDigit(ch) || ch is '_' or '.')) return false;
        }
        return true;
    }
    public static string MemberName(FieldDesc f) => ExpressionWriter.MemberName(f);
    /// <summary>A type's name as C# code names it (namespace, nesting, generic arguments).</summary>
    public static string TypeName(TypeDesc t) => ExpressionWriter.TypeName(t);
    /// <summary>"Type.Method" as a report names a method.</summary>
    public static string MethodName(MethodDesc m)
    {
        var t = m.OwningType is MetadataType mt ? mt.GetName() : ExpressionWriter.TypeName(m.OwningType);
        if (t.IndexOf('`') is int i and >= 0) t = t[..i];
        return t + "." + m.GetName();
    }

    // ------------------------------------------------------------------ the call graph

    /// <summary>A call's targets as the solve found them: the method of a direct call, the implementations over the
    /// receiver's possible types of a virtual or interface call (devirtualized where one remains).</summary>
    public IReadOnlyList<MethodDesc> CallTargets(Node call) => call.Op is Opc.Call or Opc.NewObj ? Solution.CallTargets(call) : [];

    /// <summary>Each reachable method's callees (every target of every call and constructor it makes).</summary>
    public IReadOnlyList<MethodDesc> Callees(MethodDesc m)
    {
        if (BodyOf(m) is not { } b) return [];
        return b.Blocks.SelectMany(x => x.Code).Where(n => n.Op is Opc.Call or Opc.NewObj).SelectMany(CallTargets).Distinct().ToList();
    }

    /// <summary>The call sites in the program's methods, each target of each.</summary>
    public IReadOnlyList<CallSite> CallSites => _callSites ??= BuildCallSites();
    List<CallSite>? _callSites;
    Dictionary<MethodDesc, List<CallSite>>? _callers;
    HashSet<MethodDesc>? _addressTaken;

    List<CallSite> BuildCallSites()
    {
        var r = new List<CallSite>();
        _callers = new();
        _addressTaken = [];
        foreach (var m in ProgramMethods)
        {
            if (BodyOf(m) is not { } b) continue;
            Index(m, b);
            var g = ControlFlowOf(m)!;
            foreach (var bl in b.Blocks)
                foreach (var n in bl.Code)
                {
                    if (n.Op is Opc.LdFtn or Opc.LdVirtFtn && n.X is MethodDesc f) _addressTaken.Add(f);
                    if (n.Op is not (Opc.Call or Opc.NewObj)) continue;
                    var conds = g.ConditionsOf(bl);
                    foreach (var t in CallTargets(n))
                    {
                        var s = new CallSite(m, t, n, conds);
                        r.Add(s);
                        if (!_callers.TryGetValue(t, out var l)) _callers[t] = l = [];
                        l.Add(s);
                    }
                }
        }
        return r;
    }

    /// <summary>The calls of a method in the program's code.</summary>
    public IReadOnlyList<CallSite> CallersOf(MethodDesc m) { _ = CallSites; return _callers!.TryGetValue(m, out var l) ? l : []; }

    /// <summary>The full condition an operation runs under, across calls: every path of calls from a method no program
    /// code calls (or a delegate's target, a recursion, or the cut), with the conditions along it.</summary>
    public IReadOnlyList<ConditionPath> PathConditions(MethodDesc m, Node op, int maxDepth = 16, int maxPaths = 1024)
    {
        _ = CallSites;
        var r = new List<ConditionPath>();
        var own = ConditionsOf(m, op);
        var chain = new List<CallSite>();
        var onPath = new HashSet<MethodDesc> { m };
        void Emit(MethodDesc root, PathStart start)
        {
            var calls = chain.AsEnumerable().Reverse().ToList();
            var conds = calls.SelectMany(c => c.Conditions).Concat(own).ToList();
            r.Add(new ConditionPath(root, start, calls, conds));
        }
        void Walk(MethodDesc cur, int depth)
        {
            if (r.Count >= maxPaths) return;
            var callers = CallersOf(cur);
            if (callers.Count == 0) { Emit(cur, _addressTaken!.Contains(cur) ? PathStart.Delegate : PathStart.Entry); return; }
            if (depth >= maxDepth) { Emit(cur, PathStart.Cut); return; }
            foreach (var s in callers)
            {
                if (r.Count >= maxPaths) { Emit(cur, PathStart.Cut); return; }
                chain.Add(s);
                if (!onPath.Add(s.Caller)) Emit(s.Caller, PathStart.Recursion);
                else { Walk(s.Caller, depth + 1); onPath.Remove(s.Caller); }
                chain.RemoveAt(chain.Count - 1);
            }
        }
        Walk(m, 0);
        return r;
    }

    // ------------------------------------------------------------------ ownership, aliasing, threads

    /// <summary>The solve's facts of a method (the memory model's: what it may write, its parameters' escapes, its
    /// ownership signature, whether its result is fresh, whether it may return or throw).</summary>
    public Mem.MethodFacts FactsOf(MethodDesc m) => Solution.Facts(m);

    /// <summary>The types the objects a value names can have, when the solve's type sets know them (null: any type its
    /// static type admits).</summary>
    public IEnumerable<TypeDesc>? ExactTypes(MethodDesc m, Node value) => Solution.TypeSetsSolved ? Solution.ExactTypes(m, value) : null;

    /// <summary>The allocations (newobj, newarr) whose objects a reference can name, through phis and variables; null
    /// when it can name an object made elsewhere (a parameter's, a field's, a call's result).</summary>
    public IReadOnlyCollection<Node>? AllocationSites(MethodDesc m, Node reference)
    {
        var du = DefUseOf(m);
        if (du == null) return null;
        var r = new HashSet<Node>();
        var seen = new HashSet<Node>();
        var work = new Stack<Node>();
        work.Push(reference);
        while (work.Count > 0)
        {
            var n = work.Pop();
            if (!seen.Add(n)) continue;
            switch (n.Op)
            {
                case Opc.NewObj or Opc.NewArr: r.Add(n); break;
                case Opc.Phi: foreach (var a in n.A) work.Push(a); break;
                case Opc.CastClass: work.Push(n.A[0]); break;
                case Opc.VarLd:
                    if (du.AddressesOf((int)n.I).Count > 0) return null;
                    foreach (var s in du.StoresOf((int)n.I)) work.Push(s.A[0]);
                    break;
                case Opc.LdNull: break;
                default: return null;
            }
        }
        return r;
    }

    /// <summary>Whether the object an allocation makes stays its method's own (SPEC 5.1's single owner): it is not
    /// stored, returned, thrown, or handed to a call whose parameter escapes (the solve's escape facts).</summary>
    public bool IsOwned(MethodDesc m, Node allocation)
    {
        var du = DefUseOf(m);
        if (du == null || allocation.Op is not (Opc.NewObj or Opc.NewArr)) return false;
        var seen = new HashSet<Node>();
        var work = new Stack<Node>();
        work.Push(allocation);
        while (work.Count > 0)
        {
            var v = work.Pop();
            if (!seen.Add(v)) continue;
            foreach (var u in du.UsesOf(v))
                switch (u.Op)
                {
                    case Opc.Phi or Opc.CastClass: work.Push(u); break;
                    case Opc.LdFld or Opc.LdFldA or Opc.LdLen or Opc.LdElem or Opc.LdElemA or Opc.IsInst or Opc.Cmp: break;
                    case Opc.StFld or Opc.StElem when u.A[0] == v && !u.A.Skip(1).Contains(v): break;
                    case Opc.VarSt:
                        foreach (var l in du.LoadsOf((int)u.I)) work.Push(l);
                        if (du.AddressesOf((int)u.I).Count > 0) return false;
                        break;
                    case Opc.Call or Opc.NewObj:
                    {
                        if (u.X is not MethodDesc callee) return false;
                        var targets = CallTargets(u);
                        if (targets.Count == 0) return false;
                        int first = u.Op == Opc.NewObj ? 1 : 0;
                        for (int i = 0; i < u.A.Length; i++)
                        {
                            if (u.A[i] != v) continue;
                            foreach (var t in targets)
                            {
                                var esc = Solution.Facts(t).ParamEscapes;
                                int p = i + first;
                                if (p >= esc.Length || esc[p].Escapes) return false;
                            }
                        }
                        if (u.Kind == VK.Ref && !Solution.Facts(callee).FreshReturn) return false; // (it may return it)
                        break;
                    }
                    default: return false;
                }
        }
        return true;
    }

    /// <summary>Whether two references can name the same object (false only when it is certain): by where each comes
    /// from (two different allocations; an allocation its method owns and anything from outside it), then by type.</summary>
    public bool MayAlias(MethodDesc m, Node a, Node b)
    {
        if (a.Kind != VK.Ref || b.Kind != VK.Ref) return a == b;
        if (a == b) return true;
        var sa = AllocationSites(m, a); var sb = AllocationSites(m, b);
        if (sa != null && sb != null) return sa.Overlaps(sb);
        if (sa != null && sa.All(x => IsOwned(m, x))) return false;
        if (sb != null && sb.All(x => IsOwned(m, x))) return false;
        if (a.Type is { } ta && b.Type is { } tb && !ta.IsObject && !tb.IsObject && !ta.IsInterface && !tb.IsInterface && !ta.CanCastTo(tb) && !tb.CanCastTo(ta)) return false;
        return true;
    }

    /// <summary>Thread escape and scheduling-dependent values (SPEC 6, 8).</summary>
    public ThreadInfo Threads { get; }

    // ------------------------------------------------------------------ diagnostics and sections

    public void AddCustomSection(string name, byte[] data) => _state.Sections.Add((name, data));

    public void Report(PluginSeverity severity, string id, string message, MethodDesc? method = null, Node? at = null) =>
        _state.Diagnostics.Add(new PluginDiagnostic(severity, id, _plugin + ": " + message, method, at)
        { Position = method != null ? at != null ? PositionOf(method, at) : PositionOf(method) : null });
}

static class Overlap
{
    public static bool Overlaps(this IReadOnlyCollection<Node> a, IReadOnlyCollection<Node> b) => a.Any(b.Contains);
}
