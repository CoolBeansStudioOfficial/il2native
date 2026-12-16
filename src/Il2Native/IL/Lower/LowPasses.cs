#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;
using Il2Native.IL.Opt;

namespace Il2Native.IL.Lower;

/// <summary>The middle end's passes over the whole program in the IR's low stage, before the back end gets it (SPEC 2:
/// every target-independent optimization is the middle end's).
///
/// Each step, by what it reads (docs/MIDDLE-END-PLAN.md, ME-C.2). Per function: reads its own body and frozen module state
/// only; consecutive ones are one trip through the pool (Group). Summaries: a fact per function (may throw, never returns,
/// called from loops, writes through its first parameter) made per body in parallel, propagated over the call graph, then
/// applied per body in parallel. Callee bodies: reads callees' bodies as this step leaves them; run by call-graph levels,
/// callees first (Graph.Levels). Whole module: a key per body in parallel, a serial part that only groups in list order.
///
/// | Step                                            | Kind              | How it runs                                             |
/// |-------------------------------------------------|-------------------|---------------------------------------------------------|
/// | dead functions (LowModule.MarkDead)             | whole module      | references per body in parallel; the mark serial, linear |
/// | simplify, empty cleanups                        | per function      | one group                                               |
/// | resolve forwards, pure forwarders               | whole module      | serial, linear (no key)                                 |
/// | merge identical bodies (twice)                  | whole module      | keys in parallel (each body once per call), grouping serial |
/// | may throw, call counts (Graph.Scans)            | summary           | scans per body, kept until the body changes; propagation serial |
/// | inline, inline again (tiny, fast paths, folds)  | callee bodies     | decisions in parallel on the round's start; rewrite by levels |
/// | leaf releases                                   | callee bodies     | serial (its memo reads destroy functions' bodies)       |
/// | count fast paths                                | summary           | called from loops, then the rewrite per body in parallel |
/// | share constants (twice)                         | whole module      | key per body once a run, refinement serial over hashes, slots serial, rewrite parallel |
/// | frame slots (twice)                             | callee bodies     | by levels; the folds of the promoted per body in parallel |
/// | count pairs                                     | per function      | one group                                               |
/// | fresh                                           | summary           | local facts in parallel, fixpoint serial, rewrite parallel |
/// | loop loads, static loads, count pairs again     | per function      | one group                                               |
/// | const branches, init and null checks, small blocks, init and null checks again | per function | one group           |
/// | null checks' expansion                          | summary           | called from loops, then per body in parallel            |
/// | float stores                                    | per function      | the canonical helpers made first, serial; per body in parallel |
/// | same base loads                                 | per function      | one group                                               |
/// | no return                                       | summary           | rounds: cuts per body in parallel over the frozen set, the set grown serially |
/// | count constants, if convert                     | per function      | one group                                               |
/// | back end: verify                                | per function      | parallel (dead functions not)                           |
/// | back end: translate                             | per function      | parallel; a dead function is a trap, not translated     |
/// | back end: peephole; locals; cold exits; final tidy and locals final | per function | parallel, one trip each (a may-throw summary between) |
/// | back end: frames, memory size, live, indices, types | whole module  | serial, linear                                          |
/// | back end: code section                          | per function      | bodies encoded in parallel, each into its own buffer, written in index order |
/// | back end: debug sections                        | whole module      | serial                                                  |
/// </summary>
static class LowPasses
{
    static readonly bool s_times = Environment.GetEnvironmentVariable("IL2NATIVE_TIMES") == "1";
    static readonly bool s_validate = Environment.GetEnvironmentVariable("IL2NATIVE_VALIDATE") == "1";
    /// <summary>IL2NATIVE_DUMP_LOW=text: the low form of each function whose name holds it, after every step, to stderr.</summary>
    static readonly string? s_dump = Environment.GetEnvironmentVariable("IL2NATIVE_DUMP_LOW") is { Length: > 0 } d ? d : null;

    public static void Run(LowModule m)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var cpu = s_times ? Environment.CpuUsage.TotalTime : default;
        void Step(string what)
        {
            if (s_validate) Verify(m, what);
            if (s_dump != null)
                foreach (var f in m.Functions)
                    if (!f.IsImport && f.ForwardTo == null && f.Body != null && f.Name.Contains(s_dump, StringComparison.Ordinal))
                        Console.Error.WriteLine($"==== after {what}: {f.Name}\n{LowText.Print(f)}");
            if (s_times) { var now = Environment.CpuUsage.TotalTime; Console.Error.WriteLine($"      {clock.ElapsedMilliseconds,6} ms  low passes: {what}  (cpu {(now - cpu).TotalMilliseconds:F0} ms, live {Live(m).Count})"); cpu = now; clock.Restart(); }
        }
        // (the functions no root reaches are not optimised: the back end drops them, LowModule.MarkDead)
        // (the bodies' scans made in the walk that marks the dead: the steps below read them while the bodies are unchanged)
        WalkCount.On = WalkCount.Enabled;
        WalkCount.Step = "mark dead";
        Graph.TouchAll(m);
        int dead = m.MarkDead(keepScans: true);
        var live = Live(m);
        Step($"dead functions ({dead})");
        bool[]? before = null;
        if (s_times) { before = new bool[m.Functions.Count]; for (int i = 0; i < before.Length; i++) before[i] = m.Functions[i].ForwardTo != null; }
        // (the chains of blocks lowering leaves, one block each: the shapes the passes look for, a fast path's test
        // ending its entry block, are then where they look)
        // (a try whose handler only throws again, a cleanup lowering left with nothing to clean, goes before the inliner
        // looks: a body with a handler is not inlined, and GenericEqualityComparer<int>.Equals is `x == y` but for it.)
        WalkCount.Step = "simplify, empty cleanups";
        Group(m, live, f => { bool any = Graph.Simplify(f.Body!); if (f.Body!.Regions.Count > 1) any |= CountPairs.EmptyCleanups(f.Body!); return any; });
        WalkCount.Step = "forwards, pure forwarders";
        Forwards.ResolveForwards(m);
        Forwards.ForwardPureForwarders(m);
        // (identical bodies first: a merged function's call sites count as its callers)
        WalkCount.Step = "merge";
        int merged = Forwards.MergeIdenticalBodies(m);
        WalkCount.Step = "forwards";
        Forwards.ResolveForwards(m);
        // (IL2NATIVE_TIMES: what lowering the functions merged here took, of all lowering: the most a merge of identical bodies before
        // lowering could save of it, ME-S1)
        if (before != null)
        {
            long all = 0, of = 0; int n = 0, lowered = 0, jobs = 0; var classes = new HashSet<LowFunction>(); var jobClasses = new HashSet<LowFunction>();
            for (int i = 0; i < before.Length; i++)
            {
                var f = m.Functions[i];
                if (f.LowerTicks > 0) { all += f.LowerTicks; lowered++; }
                if (!before[i] && f.ForwardTo is { } to)
                {
                    n++; of += f.LowerTicks; classes.Add(to);
                    if (f.LowerTicks > 0) { jobs++; jobClasses.Add(to); }
                }
            }
            double ms(long t) => t * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            Console.Error.WriteLine($"      low passes: identical bodies at the start: {merged} merged; {n} functions forwarded into {classes.Count} classes; of them {jobs} lowered from IL (into {jobClasses.Count} classes), their lowering {ms(of):F0} ms of {ms(all):F0} ms ({lowered} functions lowered)");
        }
        live = Live(m);
        int walkFns = live.Count;
        Step($"forwarders, merge ({merged})");
        WalkCount.Step = "may throw";
        var mt0 = Graph.MayThrow(m);
        WalkCount.Step = "inline";
        Graph.Touch(Inliner.Run(m, mt0));
        Step("inline");
        // (the releases that name their object's class: the count's test and the class's destruction, LeafReleases.cs)
        WalkCount.Step = "leaf releases";
        Graph.Touch(LeafReleases.Run(m));
        Step("leaf releases");
        // Once more: a getter is a load and a return once its variable traffic is gone (the later rounds measure it so),
        // and small enough to inline only then; a function into which code went the first time may now call one small enough. Twice more: what
        // went into a function may itself call one small enough now, a getter that forwards to a helper whose body
        // folded to a constant once what it called went in (Unsafe.SizeOf<T>, merged with another function that
        // returns the same constant), and a branch on it then folds (ConstLocals); the helper may throw no more.
        WalkCount.Step = "may throw";
        var mayThrow = Graph.MayThrow(m);
        WalkCount.Step = "inline again";
        var again = Inliner.Run(m, mayThrow, tiny: true, fastPaths: true);
        Graph.Touch(again);
        for (int round = 0, n = again.Count; round < 2 && n > 0; round++)
        {
            // (each body alone, on every core; the set of what changed is not ordered, and each body's fold is its own)
            var list = new List<LowFunction>(again.Count);
            foreach (var f in again) if (f.Body != null) list.Add(f);
            var did = new bool[list.Count];
            WalkCount.Step = "inline again: const locals, folds, tidy";
            Work.Each(list.Count, i => { var b = list[i].Body!; if (Graph.ConstLocals(b)) { Graph.FoldConstBranches(b); Inliner.Tidy(b); did[i] = true; } });
            WalkCount.Step = "may throw";
            bool folded = false;
            for (int i = 0; i < list.Count; i++) if (did[i]) { Graph.Touch(list[i]); folded = true; }
            if (folded) mayThrow = Graph.MayThrow(m);
            WalkCount.Step = "inline again";
            var more = Inliner.Run(m, mayThrow, tiny: true);
            Graph.Touch(more);
            n = more.Count;
            again.UnionWith(more);
        }
        Step("inline again");
        // (the counts' common case written out in loops: RcFastPaths.cs)
        WalkCount.Step = "count fast paths";
        if (m.CountFastPaths) Graph.Touch(RcFastPaths.Run(m, m.UsesThreads));
        WalkCount.Step = "merge again";
        Step("count fast paths");
        int mergedAgain = Forwards.MergeIdenticalBodies(m);
        Forwards.ResolveForwards(m);
        Step($"merge again ({mergedAgain})");
        if (ShareConstants.StatsOn) ShareConstants.Stats(m, Graph.MayThrow(m), false);
        // (bodies that differ only in constants and in which of such bodies they call: one, the constants its last
        // parameters, ShareConstants.cs. First the groups of one frame name; then, over what is left, those whose names
        // differ: their members stay frames, which would keep a group of one name from going to its shared body directly)
        WalkCount.Step = "may throw";
        var mt1 = Graph.MayThrow(m);
        WalkCount.Step = "share constants";
        int shared = ShareConstants.Run(m, mt1, false);
        WalkCount.Step = "may throw";
        var mt2 = Graph.MayThrow(m);
        WalkCount.Step = "share constants (lend)";
        int lent = ShareConstants.Run(m, mt2, true);
        if (ShareConstants.StatsOn) Console.Error.WriteLine($"share: {shared} functions now call a shared body, then {lent} lend");
        if (ShareConstants.WhyOn) ShareConstants.Why(m);
        live = Live(m);
        Step("share constants");
        live = MemoryAndLoops(m, live, Step);
        // (the branches on what the passes above made constants: Rt.SingleThreaded, a size once T is known, a field
        // promoted to a variable; the code only the other side ran goes before the checks look at what is left)
        Checks(m, live, Step);
        if (WalkCount.On) { WalkCount.On = false; WalkCount.Report(walkFns); }
    }

    /// <summary>The checks the code has already made, taken out (in the order the back end ran them on its instructions
    /// before they moved here): a type's initialization and a null check that follow another on every path, then once
    /// more on the final bodies, the null checks left written out where they run often, and a load repeated across
    /// stores to other bytes.</summary>
    static void Checks(LowModule m, List<LowFunction> live, Action<string> step)
    {
        // (the checks of a type's initialization that the passes since brought next to each other: the second round; the
        // copies and fills of constant size that are left become loads and stores)
        // (a pass is not run again on the body it last ran on to no effect: it would make no change again, each being a function of
        // the body (and of what the group never changes). Init checks again sees init checks' body when null checks changed nothing;
        // null checks again sees null checks' when init checks again and small blocks changed nothing)
        Group(m, live, f =>
        {
            // (init and null checks read the body's scan: a pass that changed the body lets it go at once, T)
            bool copies = false;
            bool any = T(f, WalkCount.In("checks: const branches", () => ConstBranches.Run(f.Body!, out copies)));
            bool i1 = T(f, WalkCount.In("checks: init checks", () => InitChecks.Run(f)));
            bool n1 = T(f, WalkCount.In("checks: null checks", () => NullChecks.Run(f)));
            bool i2 = !i1 && !n1 ? Unchanged(m, f, "init checks again", () => InitChecks.Run(f)) : T(f, WalkCount.In("checks: init checks again", () => InitChecks.Run(f)));
            // (small blocks starts from a memory copy or fill: const branches saw whether the body had one, and none of the passes between
            // makes one)
            bool sb = copies ? T(f, WalkCount.In("checks: small blocks", () => SmallBlocks.Run(f.Body!))) : Unchanged(m, f, "small blocks", () => SmallBlocks.Run(f.Body!));
            bool n2 = !n1 && !i2 && !sb ? Unchanged(m, f, "null checks again", () => NullChecks.Run(f)) : T(f, WalkCount.In("checks: null checks again", () => NullChecks.Run(f)));
            return any | i1 | n1 | i2 | sb | n2;
        });
        step("const branches, init checks, null checks, init checks again, small blocks, null checks again");
        // the checks left, written out where they run often
        WalkCount.Step = "null checks expanded";
        NullChecks.ExpandAll(m);
        step("null checks expanded");
        // the stores of floats .NET's NaN (SPEC 8), then a load repeated across stores to other bytes of the same object
        // (after the NaN tests are in: the float a store stored is what a load there reads back)
        WalkCount.Step = "float stores";
        FloatStores.Run(m);
        WalkCount.Step = "same base loads";
        step("float stores");
        Group(m, live, f => SameBaseLoads.Run(f, floats: true));
        step("same base loads");
        // the calls that never come back end their blocks (on the final bodies: what inlining and the checks left)
        WalkCount.Step = "no return";
        NoReturn.Run(m);
        step("no return");
        // the counts of immortal objects and of null, and the constants the passes since made, computed; a conditional
        // step without a branch
        Group(m, live, f => WalkCount.In("count constants", () => CountConstants.Run(f.Body!)) | WalkCount.In("if convert", () => IfConvert.Run(f.Body!)));
        step("count constants, if convert");
    }

    /// <summary>Passes that each read and change one body only (its nodes, blocks and ids; of other functions only their
    /// names and signatures), run one after the other on each body: one trip through the pool for the group, not one per
    /// pass (LLVM's codegen runs its function passes so). The bodies are independent, so the module is the same.</summary>
    /// <summary>(passes: whether they changed the body.) The bodies changed let their scans go (Graph.Touch), the others keep theirs and
    /// the facts kept with them. Returns per function whether it changed.</summary>
    static bool[] Group(LowModule m, List<LowFunction> fs, Func<LowFunction, bool> passes)
    {
        var changed = new bool[fs.Count];
        // (IL2NATIVE_VALIDATE: a body its passes said they left alone is the same text after)
        string?[]? before = null;
        if (s_validate) { before = new string?[fs.Count]; for (int i = 0; i < fs.Count; i++) before[i] = LowText.Print(fs[i]); }
        if (fs.Count < 64) for (int i = 0; i < fs.Count; i++) changed[i] = passes(fs[i]);
        else Work.Each(fs.Count, i => changed[i] = passes(fs[i]), 4);
        for (int i = 0; i < fs.Count; i++)
        {
            if (changed[i]) Graph.Touch(fs[i]);
            else if (before != null && LowText.Print(fs[i]) != before[i]) m.ValidationProblems.Add($"a pass changed {fs[i].Name} and said it did not");
        }
        return changed;
    }

    /// <summary>A pass's answer; a body it changed lets its scan go now (Graph.Touch), for a pass after it in the same group that reads it.</summary>
    static bool T(LowFunction f, bool changed) { if (changed) Graph.Touch(f); return changed; }

    /// <summary>A pass skipped as it would change nothing (its last run on the same body changed nothing). IL2NATIVE_VALIDATE: run anyway,
    /// and a change is a problem.</summary>
    static bool Unchanged(LowModule m, LowFunction f, string what, Func<bool> pass)
    {
        if (s_validate && pass()) lock (m.ValidationProblems) m.ValidationProblems.Add($"{what} skipped on {f.Name}, but it changed it");
        return false;
    }

    /// <summary>The functions the optimising passes run on: a body of their own, not forwarded, not dead. One list, made
    /// again only after a step that forwards, adds or takes bodies.</summary>
    static List<LowFunction> Live(LowModule m)
    {
        var l = new List<LowFunction>(m.Functions.Count);
        foreach (var f in m.Functions) if (f.Body != null && f.ForwardTo == null && !f.IsImport && !f.Dead) l.Add(f);
        return l;
    }

    /// <summary>The passes over memory and loops, on the bodies the interprocedural passes left (in the order the back end
    /// ran them on its instructions before they moved here): the frames' slots in variables, then once more (what went
    /// into a function in the first round may now go into its callers, and their struct values stay in variables in turn).</summary>
    static List<LowFunction> MemoryAndLoops(LowModule m, List<LowFunction> live, Action<string> step)
    {
        WalkCount.Step = "may throw";
        var mt3 = Graph.MayThrow(m);
        WalkCount.Step = "frame slots";
        var promoted = new List<LowFunction>(FrameSlots.Run(m, mt3));
        Graph.Touch(promoted);
        WalkCount.Step = "frame slots: const locals, folds, tidy";
        // (the constants a struct's fields hold once they are variables: the compares on them fold)
        Group(m, promoted, f => { if (!Graph.ConstLocals(f.Body!)) return false; Graph.FoldConstBranches(f.Body!); Inliner.Tidy(f.Body!); return true; });
        step("frame slots");
        // (the count pairs that cancel, the releases of variables still zero, the cleanup left with nothing to do: once the
        // frames are gone, a handler that only put the stack pointer back may be such; each body alone: of the other
        // functions it reads only the names)
        bool threads = m.UsesThreads;
        WalkCount.Step = "count pairs";
        var paired = Group(m, live, f => CountPairs.Run(f, threads));
        // (the bodies count pairs left alone, as they are now: the second round skips one still so, Graph.Touch never having let it
        // go since)
        var clean = new (FBody? Body, int Edits)[live.Count];
        for (int i = 0; i < live.Count; i++) if (!paired[i]) clean[i] = (live[i].Body, live[i].Edits);
        step("count pairs");
        WalkCount.Step = "fresh";
        Graph.Touch(Fresh.Run(m));
        step("fresh");
        WalkCount.Step = "may throw";
        var mt4 = Graph.MayThrow(m);
        WalkCount.Step = "frame slots again";
        Graph.Touch(FrameSlots.Run(m, mt4));
        step("frame slots again");
        // the loads a loop repeats (on the final bodies: the structs are in variables, the small helpers inlined), then a
        // static's reference read once before a loop that nothing in it can store to, then the count pairs once more
        var at = new Dictionary<LowFunction, int>(live.Count);
        for (int i = 0; i < live.Count; i++) at[live[i]] = i;
        Group(m, live, f =>
        {
            bool any = WalkCount.In("loop loads", () => LoopLoads.Run(f)) | WalkCount.In("static loads", () => StaticLoads.Run(f));
            // (count pairs reads the body's scan: a body changed here lets it go now, not at the group's end)
            if (any) Graph.Touch(f);
            if (!any && clean[at[f]] is var c && c.Body != null && c.Body == f.Body && c.Edits == f.Edits)
                return Unchanged(m, f, "count pairs again", () => CountPairs.Run(f, threads));
            return WalkCount.In("count pairs again", () => CountPairs.Run(f, threads)) | any;
        });
        step("loop loads, static loads, count pairs again");
        return live;
    }

    static void Verify(LowModule m, string when)
    {
        int n = 0;
        foreach (var f in m.Functions)
        {
            if (f.IsImport || f.ForwardTo != null || f.Body == null) continue;
            if (LowVerifier.Check(f, m) is { } problem && n++ < 20) m.ValidationProblems.Add($"invalid low code (after {when}): {problem}");
            // (the facts kept while a body is unchanged, Graph.Current: still the body's)
            if (Graph.CheckKept(f) is { } stale && n++ < 20) m.ValidationProblems.Add($"stale kept fact (after {when}): {stale}");
        }
    }
}
