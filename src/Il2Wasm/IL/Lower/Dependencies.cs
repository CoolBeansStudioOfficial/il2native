#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Il2Wasm.IL.Reach;
using Il2Wasm.IL.Reach.Dataflow;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

// What lowering needs, declared to the whole-program fixed point (docs/design/SHIFT-6.md 2.4, 2.5, 3.3, 6.2), after
// NativeAOT's scanner/codegen split (dotnet/runtime src/coreclr/tools/aot/ILCompiler: ILScanner declares every dependency
// codegen will have, and codegen's requests are checked against the scanner's result; MIT, (c) .NET Foundation and
// Contributors). il2wasm's code, written to that design:
// - LoweringDependencies: an IDependencySource that runs the import's own source (MethodSource) and adds, per node, what
//   lowering of that node will ask for that the IR does not show (generated parts, runtime helpers, idiom helpers);
// - IlCompiler.Require: every request lowering makes (a function, a variant, a constructed type, a dispatch stub) is
//   checked against the result; a request for an unmarked node is a compiler bug: IL2WASM_DATAFLOW_CHECK=1 fails the
//   compile naming it and its requester, a shipped compile serves it soundly (imported with every fact it reads at Bottom:
//   the final view reads Top as Bottom) and counts it;
// - IlCompiler.CompileDataflow: the engine to its fixed point, then lowering once over its final facts; after the memory
//   solve, what lowering had to import late becomes roots of the same engine, which resumes (2.5).
namespace Il2Wasm.IL.Lower;

/// <summary>The engine's final facts as lowering reads them: a cell still Top for want of a contribution (an argument of a method
/// no seen call reached, the return of a method never imported) is read as Bottom, as a finished round's facts are, so what
/// lowering imports outside the marked set is sound. A return that is Top for a method that was imported is its fixed-point value
/// (no return of it runs) and is read as the engine read it.</summary>
sealed class FinalView(Result r) : IFactView
{
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2WASM_DATAFLOW_TRACE") == "1";
    public Val Value(Cell c)
    {
        var v = r.Value(c);
        // (a return that is Top for a method that was imported: no return of it can run (it always throws), as the engine read it)
        if (v.State == Val.S.Top && c.Kind == 'r' && c.Key is MethodDesc rm && r.Value(new Cell('h', rm)).State != Val.S.Top) return v;
        if (v.State == Val.S.Top && c.Kind is 'a' or 'r')
        {
            if (s_trace && r.IsMarked(c.Key is MethodDesc m ? new MethodNode(m) : new KeyNode("-"))) Console.Error.WriteLine($"dataflow: lowering reads Top as Bottom: {c}");
            return Val.Bottom;
        }
        return v;
    }
    public TypeSet Types(Cell c) { var t = r.Types(c); return t.IsTop ? TypeSet.Bottom : t; }
    public IReadOnlyCollection<object> Set(Cell c) => r.Set(c);
    public bool IsMarked(DepNode n) => r.IsMarked(n);
}

/// <summary>The import's own source (MethodSource) and, on top of it, what each node's lowering will ask for that the IR's
/// summaries do not show (docs/design/SHIFT-6.md 2.4). One source for the node kinds both handle, so the engine (which runs
/// the first source that handles a node) runs both.</summary>
sealed class LoweringDependencies(IDependencySource inner, ISummarySource summaries, IlCompiler c) : IDependencySource
{
    public bool Handles(DepNode n) => inner.Handles(n) || n is GeneratedNode or RuntimeHelperNode or KeyNode;

    public void Dependencies(DepNode n, IFactView facts, IDepSink sink)
    {
        if (inner.Handles(n)) inner.Dependencies(n, facts, sink);
        c.LoweringNeeds(n, facts, summaries, sink);
    }
}

public sealed partial class IlCompiler
{
    /// <summary>The program reached and its facts by the dataflow engine, lowered once (IL2WASM_DATAFLOW=1); false: the rounds.</summary>
    public bool Dataflow = s_dataflow;
    /// <summary>Lowering's check against the fixed point (IL2WASM_DATAFLOW_CHECK): "1" a miss fails the compile, "log" lists the
    /// misses, null counts them.</summary>
    public string? DataflowCheck = s_flowCheck;
    /// <summary>After a Dataflow compile: the engine's resumes after the memory solve (2.5), and lowering's requests outside the
    /// fixed point (all, and those asked by marked code or generated parts).</summary>
    public int DataflowResumes { get; private set; }
    public int DataflowMisses { get; private set; }
    public int DataflowPrimaryMisses { get; private set; }
    /// <summary>A test's switch (761): no lowering needs are declared, so the check must find the requests.</summary>
    public bool DataflowNoNeeds;

    /// <summary>The fixed point lowering is checked against (IL2WASM_DATAFLOW=1); null: the rounds.</summary>
    Result? _flow;
    /// <summary>The requests lowering made for nodes the fixed point did not mark, each once, with its requester.</summary>
    internal readonly List<(DepNode Node, MethodDesc? By, string What, bool Primary)> FlowMisses = [];
    readonly HashSet<DepNode> _flowMissed = [];
    static readonly string? s_flowCheck = Environment.GetEnvironmentVariable("IL2WASM_DATAFLOW_CHECK");
    static readonly string? s_requireLog = Environment.GetEnvironmentVariable("IL2WASM_DATAFLOW_REQUIRE_LOG") is { Length: > 0 } rl ? rl : null;

    /// <summary>Lowering's check (docs/design/SHIFT-6.md 2.4, 3.3): the node a request maps to must be marked.</summary>
    internal void Require(DepNode n, string what)
    {
        if (_flow == null || _flow.IsMarked(n) || !_flowMissed.Add(n)) return;
        // (primary: asked by marked code or by the generated parts; else it follows from a miss before it)
        // (a dispatch's implementation is primary only when its slot is used and its type constructed in the fixed point: else the
        // slot's use or the type's construction is the miss before it)
        bool primary = _dispatchWhy.slot != null
            ? _flow.IsMarked(new SlotUseNode(_dispatchWhy.slot)) && _flow.IsMarked(new ConstructedNode(_dispatchWhy.type))
            : _compiling == null || _flow.IsMarked(new MethodNode(_compiling));
        FlowMisses.Add((n, _compiling, _compiling != null ? what : what + " " + Asker(), primary));
    }

    /// <summary>For a request no method's lowering made: the compiler's methods that made it, innermost first.</summary>
    static string Asker()
    {
        var names = new List<string>();
        foreach (var fr in new StackTrace(2, false).GetFrames())
        {
            var mb = fr.GetMethod();
            if (mb == null || mb.Name is "FunctionFor" or "VariantFor" or "Constructed" or "DispatchFor" or "Require" or "CoreMethod" or "TryCoreMethod") continue;
            names.Add(mb.DeclaringType?.Name + "." + mb.Name);
            if (names.Count == 3) break;
        }
        return "(gen " + string.Join(" < ", names) + ")";
    }

    /// <summary>What lowering of a node will ask for that the IR does not show (docs/design/SHIFT-6.md 2.4). The node's
    /// lowering is this compiler's (the engine's host); requests are named by the node they map to (Require).</summary>
    internal void LoweringNeeds(DepNode n, IFactView facts, ISummarySource summaries, IDepSink sink)
    {
        if (DataflowNoNeeds && n is not RuntimeHelperNode) return;
        switch (n)
        {
            case RootNode:
                // (the runtime's entry points the generated code always calls: Finish, MainExport, the throw hook and catch, Filters.cs, DebugInfo.cs)
                Helper(sink, "Il2Wasm.Runtime", "Rt", "FreeObject", "destroy's free (Finish)");
                Helper(sink, "Il2Wasm.Runtime", "ThrowHelpers", "NullReference", "rt.non_null (Finish)");
                Helper(sink, "Il2Wasm.Runtime", "Rt", "OnThrow", "rt.throw_hook (Finish)");
                Helper(sink, "Il2Wasm.Runtime", "Rt", "OnCatch", "rt.on_catch (Finish)");
                if (_flowEntry != null)
                {
                    Helper(sink, "Il2Wasm.Runtime", "Rt", "ReportUnhandled", "main export");
                    if (!_flowEntry.Signature.ReturnType.IsWellKnownType(WellKnownType.Int32)) Helper(sink, "System", "Environment", "get_ExitCode", "main export");
                }
                if (LiveCounter != null) RuntimeHelper(sink, LiveCounter, "il2wasm_live");
                if (Ir.Constants.MemStats) Helper(sink, "Il2Wasm.Runtime", "Rt", "MemStatsReport", "il2wasm_memstats");
                break;
            case RuntimeHelperNode { Helper: var h }:
                // (the generated code calls it with arguments of its own)
                sink.Static(new MethodNode(h), "helper");
                Unknown(h, sink);
                break;
            case KeyNode { Key: PlanGroups }:
                // (the memory plan has cycle groups: the group fallback's runtime, Groups.cs RequestGroupRuntime and the arena stores)
                foreach (var name in s_arenaHelpers) Helper(sink, "Il2Wasm.Runtime", "Rt", name, "the plan's groups");
                break;
            case KeyNode { Key: PlanKeepers }:
                // (the plan returns a keeper: Memory/Plan.cs's Rt.ReturnKeepers calls)
                foreach (var name in new[] { "Hold", "HoldFrom", "Take" }) Helper(sink, "Il2Wasm.Runtime", "Rt+ReturnKeepers", name, "the plan's keepers");
                break;
            case ConstructedNode { Type: ArrayType { ElementType.IsValueType: true } at }:
                // (a value element's box is made by the runtime: Constructed's rule)
                sink.Static(new ConstructedNode(at.ElementType), "element box");
                break;
            case MethodNode { Method: var m }:
            {
                if (_shapeNeeds?.TryGetValue(m, out var shape) == true)
                    foreach (var (node, why) in shape) sink.Static(node, why);
                if (m.GetTypicalMethodDefinition() is EcmaMethod em)
                {
                    // (a P/Invoke or an internal call: the runtime's method that serves it, FunctionFor's NativeFunction)
                    if ((em.IsPInvoke || em.IsInternalCall) && NativeMethod(m) is { } server) RuntimeHelper(sink, server, "native server");
                }
                var sum = summaries.Summary(m);
                // (string's constructors are its static Ctor methods, as NewObj lowers them: the summary has the .ctor in Direct and the
                // Ctor in Calls, so the import's source does not follow it; TEMPORARY until core's MethodSource does)
                if (sum != null)
                    foreach (var d in sum.Direct)
                        if (d.OwningType.IsString && d.IsConstructor && ((Il2Wasm.IL.Memory.IReachHost)this).ConstructorTarget(d) is { } ctor && ctor != d) RuntimeHelper(sink, ctor, "string constructor");
                // (a method the import's source does not import (an intrinsic, a P/Invoke, no IL) has no return fact: Bottom, not Top, or its
                // callers read the optimistic end forever while lowering reads Bottom; TEMPORARY until core's MethodSource contributes it)
                // (once given it stays given: a later visit that finds a summary must not raise the contribution, the engine's sources being monotone)
                if (!m.Signature.ReturnType.IsVoid && (sum == null ? _bottomReturns.TryAdd(m, 0) || true : _bottomReturns.ContainsKey(m)))
                    sink.Contribute(new Cell('r', m), Val.Bottom);
                break;
            }
        }
    }

    internal const string PlanGroups = "plan: groups", PlanKeepers = "plan: keepers";
    static readonly string[] s_arenaHelpers = ["ArenaRetain", "ArenaRelease", "AllocObjectArena", "FreeObjectArena", "ArenaVisit", "ArenaVisitElement",
        "ArenaArrayCopy", "ArenaArrayClear", "ArenaLink", "ArenaUnlink", "ArenaLinkAt", "ArenaUnlinkAt", "ArenaPin", "ArenaPinElements", "ArenaLinkFresh",
        "ArenaUnlinkFresh", "ArenaMove", "ArenaLinkDependent", "ArenaUnlinkDependent"];

    /// <summary>The plan's helper families the solve picked (docs/design/SHIFT-6.md 2.5): roots of the engine after the solve.</summary>
    IEnumerable<DepNode> PlanKeys()
    {
        if (Groups.Any) yield return new KeyNode(PlanGroups);
        if (Il2Wasm.IL.Memory.Pipeline.Planned) yield return new KeyNode(PlanKeepers);
    }

    /// <summary>The entry of the program the engine reaches (its host's), for the main export's needs.</summary>
    MethodDesc? _flowEntry;
    /// <summary>The engine's host: what each import's IR shape needs of lowering, recorded at import (Phases.cs).</summary>
    System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, List<(DepNode, string)>>? _shapeNeeds;
    readonly System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, byte> _bottomReturns = new();

    static void Unknown(MethodDesc m, IDepSink sink)
    {
        int n = m.Signature.Length + (m.Signature.IsStatic ? 0 : 1);
        for (int i = 0; i < n; i++) sink.Contribute(new Cell('a', m, i), Val.Bottom);
    }

    void RuntimeHelper(IDepSink sink, MethodDesc m, string why) => sink.Static(new RuntimeHelperNode(m), why);

    void Helper(IDepSink sink, string ns, string type, string name, string why)
    {
        if (HelperMethod(ns, type, name) is { } m) sink.Static(new RuntimeHelperNode(m), why);
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string, string), MethodDesc?> _helpers = new();

    /// <summary>A CoreLib method by namespace, type ("Outer+Nested") and name, as CoreMethod finds it (without its indirect mark).</summary>
    MethodDesc? HelperMethod(string ns, string type, string name) => _helpers.GetOrAdd((ns, type, name), k =>
    {
        var parts = k.Item2.Split('+');
        MetadataType? t = _ctx.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes(k.Item1), System.Text.Encoding.UTF8.GetBytes(parts[0]), throwIfNotFound: false) as MetadataType;
        for (int i = 1; i < parts.Length && t != null; i++) t = t.GetNestedType(System.Text.Encoding.UTF8.GetBytes(parts[i]));
        return t?.GetMethods().FirstOrDefault(m => m.GetName() == k.Item3);
    });

    /// <summary>What an import's IR shape makes lowering ask for (the facet of docs/design/SHIFT-6.md 3.1 for needs): the runtime
    /// helpers FunctionLowering and the rt.* parts call for its operations. Conservative where lowering's choice depends on a
    /// fact it reads later (a null or bounds check lowering may drop): declaring more costs size, never soundness.</summary>
    internal List<(DepNode, string)> ShapeNeeds(Il2Wasm.IL.Ir.Body b)
    {
        var r = new List<(DepNode, string)>();
        var seen = new HashSet<DepNode>();
        void H(string ns, string type, string name, string why)
        {
            if (HelperMethod(ns, type, name) is { } m && seen.Add(new RuntimeHelperNode(m))) r.Add((new RuntimeHelperNode(m), why));
        }
        foreach (var bl in b.Blocks)
            foreach (var n in bl.Code)
                switch (n.Op)
                {
                    case Il2Wasm.IL.Ir.Opc.LdElem or Il2Wasm.IL.Ir.Opc.LdElemA or Il2Wasm.IL.Ir.Opc.StElem:
                        H("Il2Wasm.Runtime", "ThrowHelpers", "IndexOutOfRange", "rt.elem_addr");
                        if (n.Op == Il2Wasm.IL.Ir.Opc.StElem && n.A.Length > 2 && n.A[2].Kind == Il2Wasm.IL.Ir.VK.Ref) H("Il2Wasm.Runtime", "Rt", "StoreCheck", "stelem.ref");
                        if (n.Op == Il2Wasm.IL.Ir.Opc.LdElemA) H("System", "ThrowHelper", "ThrowArrayTypeMismatchException", "ldelema");
                        break;
                    case Il2Wasm.IL.Ir.Opc.Bin when n.Kind is Il2Wasm.IL.Ir.VK.I32 or Il2Wasm.IL.Ir.VK.I64 or Il2Wasm.IL.Ir.VK.Ptr:
                        if ((Il2Wasm.IL.Ir.BinOp)n.Sub is Il2Wasm.IL.Ir.BinOp.Div or Il2Wasm.IL.Ir.BinOp.DivUn or Il2Wasm.IL.Ir.BinOp.Rem or Il2Wasm.IL.Ir.BinOp.RemUn)
                        { H("Il2Wasm.Runtime", "ThrowHelpers", "DivideByZero", "rt.checked"); H("Il2Wasm.Runtime", "ThrowHelpers", "Overflow", "rt.checked"); }
                        if (n.Ovf) H("Il2Wasm.Runtime", "ThrowHelpers", "Overflow", "rt.checked");
                        break;
                    case Il2Wasm.IL.Ir.Opc.Conv when n.Ovf:
                        H("Il2Wasm.Runtime", "ThrowHelpers", "Overflow", "rt.conv_ovf");
                        break;
                    case Il2Wasm.IL.Ir.Opc.NewArr:
                        H("Il2Wasm.Runtime", "Rt", "AllocArray", "newarr");
                        break;
                    case Il2Wasm.IL.Ir.Opc.NewObj or Il2Wasm.IL.Ir.Opc.Box:
                        H("Il2Wasm.Runtime", "Rt", "AllocObject", "allocation");
                        break;
                    case Il2Wasm.IL.Ir.Opc.TypeOf:
                        H("System", "Type", "FromId", "typeof");
                        break;
                    case Il2Wasm.IL.Ir.Opc.CastClass or Il2Wasm.IL.Ir.Opc.UnboxAny or Il2Wasm.IL.Ir.Opc.Unbox:
                        H("Il2Wasm.Runtime", "ThrowHelpers", "InvalidCast", "cast");
                        break;
                    case Il2Wasm.IL.Ir.Opc.LdSFld or Il2Wasm.IL.Ir.Opc.StSFld or Il2Wasm.IL.Ir.Opc.LdSFldA when n.X is FieldDesc { OwningType: MetadataType { HasStaticConstructor: true } }:
                        H("Il2Wasm.Runtime", "ThrowHelpers", "TypeInitFailed", "static constructor check (Statics.cs)");
                        break;
                    case Il2Wasm.IL.Ir.Opc.Call or Il2Wasm.IL.Ir.Opc.NewObj when n.X is MethodDesc { OwningType: MetadataType { HasStaticConstructor: true } } cm && cm.Signature.IsStatic || n.Op == Il2Wasm.IL.Ir.Opc.NewObj:
                        H("Il2Wasm.Runtime", "ThrowHelpers", "TypeInitFailed", "static constructor check (Statics.cs)");
                        break;
                }
        return r;
    }

    /// <summary>IL2WASM_DATAFLOW=1: the program reached by the dataflow engine (Reach/Dataflow), lowered once over its final
    /// facts; the memory solve's late needs resume the engine (docs/design/SHIFT-6.md 2.5).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    byte[] CompileDataflow(MethodDesc? entry)
    {
        var sw = Stopwatch.StartNew();
        // (the engine's imports are a compiler of their own: what they record into its facts is the engine's, not lowering's)
        var x = new IlCompiler(_ctx) { StackSize = StackSize, MaxPages = MaxPages, Lenient = Lenient, Checked = Checked, _round = 0, FinalRound = false };
        CarryOver(x);
        x._pluginState = _pluginState;
        x.DataflowNoNeeds = DataflowNoNeeds;
        x._flowEntry = entry;
        x._shapeNeeds = new();
        IDataflowHost h = x;
        var roots = h.Roots(entry).Distinct().ToList();
        if (ImportCache.On) x.Facts.Cache ??= Facts.Cache ?? new ImportCache();
        var src = new MethodSource(h, roots);
        var o = new EngineOptions { ImportConfig = x.DataflowImportConfig(), Check = DataflowCheck is "1" or "log" };
        // (a source that is not monotone is counted and named: the sources the other pieces own are not all yet)
        if (o.Check) { o.CheckLog = true; o.CheckPrint = DataflowCheck == "log"; }
        var e = new Engine([new LoweringDependencies(src, src, x)], o);
        e.Root(new RootNode("program"), "roots");
        var r = e.Run();
        bool trace = Environment.GetEnvironmentVariable("IL2WASM_DATAFLOW_TRACE") == "1" || Environment.GetEnvironmentVariable("IL2WASM_IL_ROUNDS_TRACE") == "1";
        void Report(string what) => Console.Error.WriteLine($"dataflow: {what}: {r.NodesOf<MethodNode>().Count()} methods ({r.LiveNodes.OfType<MethodNode>().Count()} live), {r.NodesOf<ConstructedNode>().Count()} constructed types, {r.NodesOf<SlotUseNode>().Count()} slots; {src.Imports} imports, {e.Redone} redone, {e.Batches} batches{(o.Check ? $", {e.ViolationsOf.Count} not monotone" : "")}; at {sw.ElapsedMilliseconds} ms");
        if (trace) Report("fixed point");
        for (int resume = 0; ; resume++)
        {
            var c = FreshRound(1 + resume, true);
            c._flow = r;
            c.Facts.NoIdioms = x.Facts.NoIdioms;
            // (lowering's own imports and fact reads see the final facts, read-only, Top read as Bottom)
            c.Facts.Previous = new RoundFacts([], new(), [], new(), new()) { EngineMode = true, PreinitValue = c.Facts.PreinitStatic };
            // (the solve covers every live method and constructed type: lowering takes their imports from it)
            c._seedMethods = r.LiveNodes.OfType<MethodNode>().Select(m => m.Method).ToList();
            c._seedTypes = r.LiveNodes.OfType<ConstructedNode>().Select(t => t.Type).ToList();
            var before = RoundFacts.Current;
            RoundFacts.Current = new FinalView(r);
            try
            {
                c.ReachPhase(entry);
                c.SolvePhase();
                // (the helpers the solve's plan picks are roots of the same engine, which resumes; the solve runs again only when
                // the marked set changed, 2.5)
                var keys = c.PlanKeys().Where(k => !r.IsMarked(k)).ToList();
                if (keys.Count > 0 && resume < MaxResumes)
                {
                    int marked = e.NodeCount;
                    foreach (var k in keys) e.Root(k, "the memory plan");
                    r = e.Run();
                    if (trace) Report($"resume {resume + 1} (plan: {string.Join(", ", keys)})");
                    if (e.NodeCount != marked) continue;
                }
                c._main = c.LowerPhase(entry);
                c._solver!.Report();
                // (lowering imported late what no node declared (a miss, which the check reports): the engine resumes from it, so
                // that its solve covers it, unless no more resumes are left)
                if (c._solver?.NeedsAnotherRound == true && resume < MaxResumes)
                {
                    int marked = e.NodeCount;
                    foreach (var m in c._solver.LateMethods) e.Root(new MethodNode(m), "lowering: late import");
                    r = e.Run();
                    if (trace) Report($"resume {resume + 1} (late imports)");
                    if (e.NodeCount != marked) continue;
                }
                c.WriteLinkSites();
                c._solver?.CheckEncodable();
                var bytes = c.Emit(c._main);
                DataflowResumes = resume;
                ReportMisses(c, entry);
                Diagnostics.AddRange(c.Diagnostics);
                FinalTypes = c.FinalTypeMap(); FinalEscape = c._escape; SourceMap = c.SourceMap;
                if (trace) Report($"lowered after {resume} resumes, {c._functions.Count} functions");
                if (Environment.GetEnvironmentVariable("IL2WASM_DATAFLOW_GRAPH") is { Length: > 0 } g) { using var w = new System.IO.StreamWriter(g); r.WriteGraph(w); }
                return bytes;
            }
            finally { RoundFacts.Current = before; }
        }
    }

    /// <summary>The engine's resumes after the memory solve (docs/design/SHIFT-6.md 2.5: zero or one expected).</summary>
    const int MaxResumes = 4;

    /// <summary>Lowering's requests outside the fixed point (2.4): a hard error under IL2WASM_DATAFLOW_CHECK=1, listed with
    /// =log; counted on stderr and in IL2WASM_DATAFLOW_REQUIRE_LOG (one line per compile).</summary>
    void ReportMisses(IlCompiler c, MethodDesc? entry)
    {
        var all = c.FlowMisses;
        var misses = all.Where(m => m.Primary).ToList();
        DataflowMisses = all.Count; DataflowPrimaryMisses = misses.Count;
        if (s_requireLog != null)
            lock (s_requireLogLock)
                System.IO.File.AppendAllLines(s_requireLog, [$"{Program(entry)}\t{misses.Count}\t{all.Count}\t" +
                    string.Join(" | ", misses.Select(m => m.Node + " <- " + (m.By?.ToString() ?? "") + " " + m.What).Select(s => s.Replace('\t', ' ').Replace('\n', ' ')))]);
        if (all.Count == 0) return;
        var text = string.Join("\n", misses.Select(m => $"  {m.Node} <- {(m.By != null ? m.By + " " : "")}{m.What}"));
        if (DataflowCheck == "1") throw new InvalidOperationException($"dataflow: lowering asked for {all.Count} nodes the fixed point did not mark ({misses.Count} by marked code or generated parts; docs/design/SHIFT-6.md 2.4):\n{text}");
        Console.Error.WriteLine($"dataflow: lowering asked for {all.Count} nodes the fixed point did not mark, {misses.Count} by marked code or generated parts{(DataflowCheck == "log" ? ":\n" + text : "")}");
    }

    static readonly object s_requireLogLock = new();
    static string Program(MethodDesc? entry) => entry?.OwningType.GetTypeDefinition() is MetadataType t ? t.Module.ToString() ?? "-" : "-";
}
