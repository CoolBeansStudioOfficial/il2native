#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// The compile's driver (SPEC 2.1, docs/MIDDLE-END-PLAN.md phase A): scan to the fixed point, solve once, lower once, emit.
//
//   scan    the engine's fixed point; then, until a pass adds no node: the generators' requests and the scan's steps that read the
//           fixed point whole (RequestPass.cs, Dependencies.cs ScanSteps), which need no solve. The memory plan's helper families are
//           declared by the engine's sources (LoweringNeeds' plan keys), so nothing the solve finds resumes the engine.
//   solve   once, over the live set.
//   lower   every marked method and the generated parts, once, over the solved program.
//   emit    the module.
//
// What the solve or lowering asks for that the scan did not mark is a gap of the scan: the compile's error, naming the asks. The
// engine is never resumed after the solve, and lowering is never run again.
public sealed partial class IlCompiler
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    byte[] CompileClosed(MethodDesc? entry)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (x, e, src, o) = FlowEngine(entry);
        PhaseLog.Mark("r0 engine start");
        var r = e.Run();
        PhaseLog.Mark("r0 engine");
        bool trace = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_TRACE") == "1" || Environment.GetEnvironmentVariable("IL2NATIVE_IL_ROUNDS_TRACE") == "1";
        string? list = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_MISSES") is { Length: > 0 } lf ? lf : null;
        void Report(string what) => Console.Error.WriteLine($"dataflow: {what}: {CountOf<MethodNode>(r.Nodes)} methods ({CountOf<MethodNode>(r.LiveNodes)} live), {CountOf<ConstructedNode>(r.Nodes)} constructed types, {CountOf<SlotUseNode>(r.Nodes)} slots; {src.Imports} imports, {e.Redone} redone, {e.Batches} batches{(o.Check ? $", {e.ViolationsOf.Count} not monotone" : "")}; at {sw.ElapsedMilliseconds} ms");
        if (trace) Report("fixed point");
        // (the solve's and lowering's imports go to a cache of their own, which reads the engine's: the engine never takes one of theirs,
        // and only the engine's go to the store)
        var lowerCache = x.Facts.Cache is { } engineCache ? new ImportCache(readFrom: engineCache) : null;

        // (a compiler over the fixed point as it stands: lowering's, or a request pass's)
        IlCompiler Over(Result at, int n)
        {
            var c = FreshRound(n, true);
            c.Facts.Cache = lowerCache;
            c._flow = at;
            c.Facts.NoIdioms = x.Facts.NoIdioms;
            // (its own imports and fact reads see the final facts, read-only, Top read as Bottom)
            c.Facts.Previous = new RoundFacts { PreinitValue = c.Facts.PreinitStatic };
            return c;
        }

        // (the engine resumes from the nodes; whether the fixed point grew)
        bool Resume(List<(DepNode Node, string Why)> nodes, string what)
        {
            int marked = e.NodeCount;
            bool newLive = false;
            foreach (var (n, why) in nodes) { if (!r.IsLive(n)) newLive = true; e.Root(n, why); }
            PhaseLog.Mark("r0 before resume");
            r = e.Run();
            PhaseLog.Mark("r0 engine");
            if (trace) Report($"{what}: {nodes.Count} nodes");
            return newLive || e.NodeCount != marked;
        }

        int compilers = 0;
        var before = RoundFacts.Current;
        try
        {
            // ---- scan: the generators' requests and the scan's steps, each pass over the fixed point as it stands, until a pass adds nothing
            for (int pass = 0; pass < 24; pass++)
            {
                var g = Over(r, ++compilers);
                RoundFacts.Current = new FinalView(r);
                var requests = g.RequestPass(entry, r);
                PhaseLog.Mark("r0 request pass");
                if (requests.Count == 0) break;
                if (list != null) AppendShared(list, requests.Select(q => $"{Program(entry)}\t{pass}\tRequest\tFalse\t{q.Why}\t\t{q.Node}".Replace('\n', ' ')));
                if (trace) foreach (var (rn, why) in requests.Take(12)) Console.Error.WriteLine($"  request: {rn} ({why})");
                if (!Resume(requests, $"request pass {pass + 1}")) break;
            }

            // ---- solve, once: over the live set (lowering takes their imports from it)
            var c = Over(r, ++compilers);
            RoundFacts.Current = new FinalView(r);
            c.LoadPhase(entry, r);
            c.SolvePhase();
            var listed = new List<string>();
            // (the helper families the solve picked are the scan's to have declared (PlanKeys): one it did not mark is its gap)
            foreach (var k in c.PlanKeys()) if (!r.IsMarked(k)) listed.Add($"PlanKey\tTrue\tthe memory plan\t\t{k}");
            // (lowering's state the scan decides that no node stands for: the fat signatures, Dependencies.cs NoteFatSignatures)
            c.NoteFatSignatures(r);

            // ---- lower, once
            c._main = c.LowerPhase(entry);
            // (the box-from-id step: the boxable types of lowering's reflectable closure, Runtime2.cs)
            c.BoxFromIdRound();
            c._solver!.Report();

            // ---- what the solve and lowering asked for that the scan did not mark: the compile's error
            // (a type the engine took as preinitialized that lowering's checks refused keeps its constructor, which writes its statics)
            foreach (var cc in RefusedCctors(x, r)) listed.Add($"Refused\tTrue\tpreinit refused\t\t{cc}");
            if (c.BoxFromIdSeeds != null)
                foreach (var t in c.BoxFromIdSeeds)
                    if (!r.IsLive(new ConstructedNode(t))) listed.Add($"BoxFromId\tTrue\tbox from id\t\t{t}");
            int count = listed.Count + c.FlowMisses.Count;
            if (list != null)
            {
                AppendShared(list, c.FlowMisses.Select(q => $"{Program(entry)}\t0\t{q.Node.GetType().Name}\t{q.Primary}\t{q.What}\t{q.By}\t{q.Node}".Replace('\n', ' ')));
                AppendShared(list, listed.Select(a => $"{Program(entry)}\t0\t{a}".Replace('\n', ' ')));
            }
            if (trace) foreach (var (n, by, what, _) in c.FlowMisses) Console.Error.WriteLine($"  lowering miss: {n} <- {by} {what}");
            if (count > 0)
            {
                foreach (var (n, by, what, primary) in c.FlowMisses) if (primary && listed.Count < 20) listed.Add($"{n.GetType().Name}\t{what}\t{by}\t{n}");
                throw new InvalidOperationException($"closed world: lowering asked for {count} things the scan did not mark:\n" + string.Join("\n", listed.Take(20)));
            }
            return FlowEmit(c, r, entry, trace, Report);
        }
        finally { RoundFacts.Current = before; }
    }

    /// <summary>Phase 1 of a solve: the solver loads the fixed point's live set (every live method imported under the final facts, its
    /// summary taken; the live constructed types), and nothing else: the engine's reach is the program's.</summary>
    void LoadPhase(MethodDesc? entry, Result r)
    {
        _entryMethod = entry;
        _solver = new Il2Native.IL.Memory.Solver(this) { Entry = entry };
        var methods = new List<MethodDesc>();
        var types = new List<TypeDesc>();
        foreach (var n in r.LiveNodes)
            if (n is MethodNode mn) methods.Add(mn.Method);
            else if (n is ConstructedNode cn) types.Add(cn.Type);
        // (the methods code outside the IR calls, the type sets' unknown parameters: the compile's roots (the entry, the exports, the
        // plugins' and the state export's), and every live edge the IR does not show (a root, lowering's needs and plan keys, reflection,
        // a replacement: MethodSource.ReachFinds))
        var external = new HashSet<MethodDesc>(((IDataflowHost)this).Roots(entry));
        foreach (var (_, xm) in AllExports(entry)) external.Add(xm);
        foreach (var (_, to, why) in r.LiveEdges)
            if (to is MethodNode tm && !MethodSource.ReachFinds(why)) external.Add(tm.Method);
        _solver.Load(methods, types, external);
        // (the mark keeps its name: the speed gate counts it as the scan's, tools/middle-gate.mjs)
        PhaseLog.Mark($"r{_round} reach");
    }

    /// <summary>The solver over the program's fixed point, loaded and not solved, for a compiler that lowers nothing (the plugin pass's
    /// analysis, the solver's checks): the engine run from the entry and this compiler's roots, its live set loaded under its final facts.</summary>
    internal Il2Native.IL.Memory.Solver ScannedSolver(MethodDesc? entry)
    {
        var (_, e, _, _) = FlowEngine(entry);
        var r = e.Run();
        _flow = r;
        Facts.Previous = new RoundFacts { PreinitValue = Facts.PreinitStatic };
        var before = RoundFacts.Current;
        RoundFacts.Current = new FinalView(r);
        try { LoadPhase(entry, r); }
        finally { RoundFacts.Current = before; }
        return _solver!;
    }
}
