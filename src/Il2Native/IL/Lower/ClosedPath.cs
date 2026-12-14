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
//   scan    the engine's fixed point, one run: lowering's generators are rules of its nodes (Dependencies.cs LoweringNeeds,
//           GeneratorNeeds.cs), and the few rules that read the fixed point whole are its steps at the fixed point (Dependencies.cs
//           FixedPointSteps), which root what they find and let the run go on. The memory plan's helper families are declared by the
//           engine's sources (LoweringNeeds' plan keys), so nothing the solve finds resumes the engine.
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
        bool trace = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_TRACE") == "1" || Environment.GetEnvironmentVariable("IL2NATIVE_IL_ROUNDS_TRACE") == "1";
        string? list = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_MISSES") is { Length: > 0 } lf ? lf : null;
        // (the steps at the fixed point (Dependencies.cs FixedPointSteps), inside the engine's run: what each finds unmarked is rooted and the
        // run goes on; listed with the misses file's other lines)
        int step = 0;
        o.AtFixedPoint = at =>
        {
            var add = x.FixedPointSteps(at);
            if (list != null && add.Count > 0) AppendShared(list, add.Select(q => $"{Program(entry)}\t{step}\tFixedPoint\tFalse\t{q.Why}\t\t{q.Node}".Replace('\n', ' ')));
            if (trace) foreach (var (rn, why) in add.Take(12)) Console.Error.WriteLine($"  fixed point step {step}: {rn} ({why})");
            step++;
            return add;
        };
        PhaseLog.Mark("r0 engine start");
        var r = e.Run();
        PhaseLog.Mark("r0 engine");
        IlCompiler? loweringCompiler = null;
        void Report(string what) => Console.Error.WriteLine($"dataflow: {what}: {CountOf<MethodNode>(r.Nodes)} methods ({CountOf<MethodNode>(r.LiveNodes)} live), {CountOf<ConstructedNode>(r.Nodes)} constructed types, {CountOf<SlotUseNode>(r.Nodes)} slots; {x.Kept.RawImports} raw imports, {x.Kept.Specialised} specialised imports, {src.Evaluations} evaluations, {e.Redone} redone, {e.Batches} batches, {e.FixedPointSteps} steps at the fixed point{(o.Check ? $", {e.ViolationsOf.Count} not monotone" : "")}; at {sw.ElapsedMilliseconds} ms");
        if (trace) Report("fixed point");

        var before = RoundFacts.Current;
        try
        {
            // ---- solve, once: over the live set (lowering takes their imports from it), by the one compiler that lowers
            var c = FreshRound(1, true);
            // (the kept raw bodies are the compile's: the engine's host made them, the specialisation and lowering's readers take them, ME-B.1)
            c.Kept = x.Kept;
            c.ScanHost = x;
            c._flow = r;
            c.Facts.NoIdioms = x.Facts.NoIdioms;
            // (its own imports and fact reads see the final facts, read-only, Top read as Bottom)
            c.Facts.Previous = new RoundFacts { PreinitValue = c.Facts.PreinitStatic };
            // (the specialisation's: the engine's own view over the fixed point, so that its decisions are the last evaluation's)
            c.Facts.SpecialiseFacts = new RoundFacts { Optimistic = true, PreinitValue = c.Facts.PreinitStatic };
            c.Facts.SpecialiseCells = r;
            RoundFacts.Current = new FinalView(r);
            loweringCompiler = c;
            c.LoadPhase(entry, r);
            if (trace) Report("specialised");
            // (R1: every specialised import is made by the load (Specialise); nothing after it imports a body again, checked after lowering)
            int specialised = x.Kept.Specialised;
            c.SolvePhase();
            var listed = new List<string>();
            // (the helper families the solve picked are the scan's to have declared (PlanKeys): one it did not mark is its gap)
            foreach (var k in c.PlanKeys()) if (!r.IsMarked(k)) listed.Add($"PlanKey\tTrue\tthe memory plan\t\t{k}");
            // (the group run time, which the scan declared before the solve, withdrawn when the solve gave the program no group)
            c.WithdrawPlanKeys(r);
            // (lowering's state the scan decides that no node stands for: the fat signatures, Dependencies.cs NoteFatSignatures)
            c.NoteFatSignatures(r);
            PhaseLog.Mark("r1 withdraw, fat sigs");

            // ---- lower, once
            c._main = c.LowerPhase(entry);
            if (x.Kept.Specialised != specialised)
                throw new InvalidOperationException($"import once (R1): {x.Kept.Specialised - specialised} specialised imports after the freeze ({specialised} made by the load)");
            // (the box-from-id step: the boxable types of lowering's reflectable closure, Runtime2.cs)
            PhaseLog.Mark("r1 import check");
            c.BoxFromIdRound();
            c._solver!.Report();
            PhaseLog.Mark("r1 box from id, report");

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

    /// <summary>Phase 1 of a solve: the specialisation (every live method's kept raw body solved under the final facts and imported once
    /// directed by them, on all cores: Specialise), and the solver's load of the fixed point's live set (each method's specialised body and
    /// its summary; the live constructed types), and nothing else: the engine's reach is the program's.</summary>
    void LoadPhase(MethodDesc? entry, Result r)
    {
        _entryMethod = entry;
        _solver = new Il2Native.IL.Memory.Solver(this) { Entry = entry };
        var methods = new List<MethodDesc>();
        var types = new List<TypeDesc>();
        foreach (var n in r.LiveNodes)
            if (n is MethodNode mn) methods.Add(mn.Method);
            else if (n is ConstructedNode cn) types.Add(cn.Type);
        PhaseLog.Mark("r0 live lists");
        var units = Specialise(methods);
        // (the specialisation is the scan's last step: the speed gate counts it as the scan's, tools/middle-gate.mjs)
        PhaseLog.Mark("r0 specialise");
        // (the methods code outside the IR calls, the type sets' unknown parameters: the compile's roots (the entry, the exports, the
        // plugins' and the state export's), and every live edge the IR does not show (a root, lowering's needs and plan keys, reflection,
        // a replacement: MethodSource.ReachFinds))
        var external = new HashSet<MethodDesc>(((IDataflowHost)this).Roots(entry));
        foreach (var (_, xm) in AllExports(entry)) external.Add(xm);
        foreach (var (_, to, why) in r.LiveEdges)
            if (to is MethodNode tm && !MethodSource.ReachFinds(why)) external.Add(tm.Method);
        PhaseLog.Mark("r1 external roots");
        _solver.Load(methods, units, types, external);
        // (the mark keeps its name: the speed gate counts it as the scan's, tools/middle-gate.mjs)
        PhaseLog.Mark($"r{_round} reach");
    }

    /// <summary>The specialisation after the freeze (ME-B.2): each method's kept raw body solved under this compiler's facts (the final view,
    /// RoundFacts.Current) and imported once directed by them (IReachHost.Import, ProgramFacts.Specialise). Each is a function of the method
    /// and the frozen facts alone, so the list is made on all cores, each item into its own slot, joined in list order (rule 7: one worker
    /// makes the same list).</summary>
    Il2Native.IL.Memory.ImportedMethod?[] Specialise(List<MethodDesc> methods)
    {
        var units = new Il2Native.IL.Memory.ImportedMethod?[methods.Count];
        var host = (Il2Native.IL.Memory.IReachHost)this;
        if (methods.Count < 64)
        {
            for (int i = 0; i < units.Length; i++) units[i] = host.Import(methods[i]);
            return units;
        }
        var view = RoundFacts.Current;
        Il2Native.IL.Ir.Work.Each(units.Length, i =>
        {
            // (the final view is the thread's: set on the pool's worker for the item)
            var had = RoundFacts.Current;
            RoundFacts.Current = view;
            try { units[i] = host.Import(methods[i]); }
            finally { RoundFacts.Current = had; }
        });
        return units;
    }

    /// <summary>The solver over the program's fixed point, loaded and not solved, for a compiler that lowers nothing (the plugin pass's
    /// analysis, the solver's checks): the engine run from the entry and this compiler's roots, its live set loaded under its final facts.</summary>
    internal Il2Native.IL.Memory.Solver ScannedSolver(MethodDesc? entry)
    {
        var (x, e, _, o) = FlowEngine(entry);
        // (the same fixed point as the closed path's: its steps at the fixed point too)
        o.AtFixedPoint = x.FixedPointSteps;
        var r = e.Run();
        _flow = r;
        Kept = x.Kept;
        Facts.Previous = new RoundFacts { PreinitValue = Facts.PreinitStatic };
        Facts.SpecialiseFacts = new RoundFacts { Optimistic = true, PreinitValue = Facts.PreinitStatic };
        Facts.SpecialiseCells = r;
        var before = RoundFacts.Current;
        RoundFacts.Current = new FinalView(r);
        try { LoadPhase(entry, r); }
        finally { RoundFacts.Current = before; }
        return _solver!;
    }
}
