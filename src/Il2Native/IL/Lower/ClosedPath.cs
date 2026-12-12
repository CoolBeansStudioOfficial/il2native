#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// The closed path's driver (SPEC 2.1, docs/MIDDLE-END-PLAN.md phase A): scan to the fixed point, solve, lower once, emit.
//
//   scan    the engine's fixed point; then, until neither adds a node:
//             the generators' requests (RequestPass.cs), which need no solve;
//             the solve, then the memory plan's keys and the rules that read the solve (ScanRoots).
//   lower   every marked method and the generated parts, once, over the solved program.
//   emit    the module.
//
// What lowering asks for that the scan did not mark is a gap of the scan. IL2NATIVE_CLOSED=strict: the compile's error,
// naming the asks. Otherwise (while gaps remain) the asks are rooted and the program is scanned, solved and lowered again,
// MaxResumes times at most: each such lowering is listed (IL2NATIVE_DATAFLOW_MISSES) as work left, never as a program
// that fails.
public sealed partial class IlCompiler
{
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
        // (lowering's imports go to a cache of their own, which reads the engine's: the engine never takes one of lowering's)
        var lowerCache = x.Facts.Cache is { } engineCache ? new ImportCache(sameCompile: true) { ReadFrom = engineCache, HasPlugins = engineCache.HasPlugins, PluginConfig = engineCache.PluginConfig } : null;
        _earlierPrimaryMisses = 0;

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

        // (afterSolve: the engine's resumes after a solve, the plan's keys' and the scan rules' and a lowering's, DataflowResumes)
        int compilers = 0, steps = 0, afterSolve = 0;
        IlCompiler? earlier = null;
        for (int lowerings = 1; ; lowerings++)
        {
            // (an earlier lowering's primary asks, which the engine resumed from: counted for DataflowRequests)
            if (earlier != null) foreach (var m in earlier.FlowMisses) if (m.Primary) _earlierPrimaryMisses++;
            var before = RoundFacts.Current;
            try
            {
                // ---- scan: the generators' requests, then the solve and what reads it, until nothing is added
                IlCompiler c;
                for (; ; steps++)
                {
                    for (int pass = 0; !s_noRequestPass && pass < 24; pass++)
                    {
                        var g = Over(r, ++compilers);
                        g._resumeLeft = true;
                        RoundFacts.Current = new FinalView(r);
                        var requests = g.RequestPass(entry, r);
                        PhaseLog.Mark("r0 request pass");
                        if (requests.Count == 0) break;
                        if (list != null) AppendShared(list, requests.Select(q => $"{Program(entry)}\t{pass}\tRequest\tFalse\t{q.Why}\t\t{q.Node}".Replace('\n', ' ')));
                        if (trace) foreach (var (rn, why) in requests.Take(12)) Console.Error.WriteLine($"  request: {rn} ({why})");
                        if (!Resume(requests, $"request pass {pass + 1}")) break;
                    }
                    c = Over(r, ++compilers);
                    // (the solve covers every live method and constructed type: lowering takes their imports from it)
                    c._seedMethods = [];
                    c._seedTypes = [];
                    foreach (var n in r.LiveNodes)
                        if (n is MethodNode mn) c._seedMethods.Add(mn.Method);
                        else if (n is ConstructedNode cn) c._seedTypes.Add(cn.Type);
                    // (the seeds with a caller the solver's reach doesn't see stay external roots of the solve, unknown arguments: a live edge
                    // into them that isn't one the reach makes too, MethodSource.ReachFinds)
                    c._externalSeeds = [];
                    foreach (var (_, to, why) in r.LiveEdges)
                        if (to is MethodNode tm && !MethodSource.ReachFinds(why)) c._externalSeeds.Add(tm.Method);
                    c._resumeLeft = !s_closedStrict && lowerings <= MaxResumes;
                    RoundFacts.Current = new FinalView(r);
                    c.ReachPhase(entry);
                    c.SolvePhase();
                    var found = new List<(DepNode, string)>();
                    foreach (var k in c.PlanKeys()) if (!r.IsMarked(k)) found.Add((k, "the memory plan"));
                    found.AddRange(c.ScanRoots(r));
                    if (found.Count == 0 || steps >= 24) break;
                    afterSolve++;
                    if (!Resume(found, "scan")) break;
                }
                earlier = c;

                // ---- lower, once
                c._main = c.LowerPhase(entry);
                // (the box-from-id step: the boxable types of lowering's reflectable closure that nothing constructed, Runtime2.cs)
                c.BoxFromIdRound();
                c._solver!.Report();

                // ---- what lowering asked for that the scan did not mark
                var asks = new List<(DepNode Node, string Why)>();
                var seen = new HashSet<DepNode>();
                void Ask(DepNode n, string why) { if (seen.Add(n)) asks.Add((n, why)); }
                var listed = new List<string>();
                // (a type the engine took as preinitialized that lowering's checks refused keeps its constructor, which writes its statics)
                foreach (var cc in RefusedCctors(x, r)) { Ask(new MethodNode(cc), "lowering: preinit refused"); listed.Add($"Refused\tTrue\tpreinit refused\t\t{cc}"); }
                var made = new List<TypeDesc>();
                var helpers = new List<MethodDesc>();
                foreach (var (n, _, _, _) in c.FlowMisses)
                    if (n is ConstructedNode { Type: var t }) made.Add(t);
                    else if (n is RuntimeHelperNode { Helper: var hm }) helpers.Add(hm);
                made.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
                helpers.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
                foreach (var t in made) Ask(new ConstructedNode(t), "lowering: constructed");
                foreach (var hm in helpers) Ask(new RuntimeHelperNode(hm), "lowering: core method of generated code");
                if (c.BoxFromIdSeeds != null)
                    foreach (var t in c.BoxFromIdSeeds)
                        if (!r.IsLive(new ConstructedNode(t))) { Ask(new ConstructedNode(t), "lowering: box from id"); listed.Add($"BoxFromId\tTrue\tbox from id\t\t{t}"); }
                if (c._solver.NeedsAnotherRound)
                    foreach (var m in c._solver.LateMethods)
                        if (!r.IsMarked(new MethodNode(m))) { Ask(new MethodNode(m), "lowering: late import"); listed.Add($"Late\tTrue\tlate import\t\t{m}"); }
                int count = listed.Count + c.FlowMisses.Count;
                if (list != null)
                {
                    AppendShared(list, c.FlowMisses.Select(q => $"{Program(entry)}\t{lowerings - 1}\t{q.Node.GetType().Name}\t{q.Primary}\t{q.What}\t{q.By}\t{q.Node}".Replace('\n', ' ')));
                    AppendShared(list, listed.Select(a => $"{Program(entry)}\t{lowerings - 1}\t{a}".Replace('\n', ' ')));
                }
                if (trace) foreach (var (n, by, what, _) in c.FlowMisses) Console.Error.WriteLine($"  lowering miss: {n} <- {by} {what}");
                if (count > 0)
                {
                    if (s_closedStrict)
                    {
                        foreach (var (n, by, what, primary) in c.FlowMisses) if (primary && listed.Count < 20) listed.Add($"{n.GetType().Name}\t{what}\t{by}\t{n}");
                        throw new InvalidOperationException($"closed world: lowering asked for {count} things the scan did not mark:\n" + string.Join("\n", listed.Take(20)));
                    }
                    if (trace) Report($"lowering {lowerings} asked for {count} things the scan did not mark");
                    if (asks.Count > 0 && lowerings <= MaxResumes) { afterSolve++; if (Resume(asks, $"lowering {lowerings}'s asks")) continue; }
                }
                return FlowEmit(c, r, entry, afterSolve, lowerings - 1, trace, Report);
            }
            finally { RoundFacts.Current = before; }
        }
    }
}
