#nullable enable
using System;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Opt;

namespace Il2Native.IL.Lower;

/// <summary>The middle end's passes over the whole program in the IR's low stage, before the back end gets it (SPEC 2:
/// every target-independent optimization is the middle end's). Each pass has its IL2NATIVE_NO_* switch.</summary>
static class LowPasses
{
    static readonly bool s_times = Environment.GetEnvironmentVariable("IL2NATIVE_TIMES") == "1";
    static readonly bool s_noConstLocals = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CONST_LOCALS") == "1";
    static readonly bool s_validate = Environment.GetEnvironmentVariable("IL2NATIVE_VALIDATE") == "1";
    /// <summary>IL2NATIVE_DUMP_LOW=text: the low form of each function whose name holds it, after every step, to stderr.</summary>
    static readonly string? s_dump = Environment.GetEnvironmentVariable("IL2NATIVE_DUMP_LOW") is { Length: > 0 } d ? d : null;

    public static void Run(LowModule m)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Step(string what)
        {
            if (s_validate) Verify(m, what);
            if (s_dump != null)
                foreach (var f in m.Functions)
                    if (!f.IsImport && f.ForwardTo == null && f.Body != null && f.Name.Contains(s_dump, StringComparison.Ordinal))
                        Console.Error.WriteLine($"==== after {what}: {f.Name}\n{LowText.Print(f)}");
            if (s_times) { Console.Error.WriteLine($"      {clock.ElapsedMilliseconds,6} ms  low passes: {what}"); clock.Restart(); }
        }
        // (the chains of blocks lowering leaves, one block each: the shapes the passes look for, a fast path's test
        // ending its entry block, are then where they look)
        Each(m.Functions.Where(f => f.Body != null && f.ForwardTo == null).ToList(), f => Graph.Simplify(f.Body!));
        // (a try whose handler only throws again, a cleanup lowering left with nothing to clean, goes before the inliner
        // looks: a body with a handler is not inlined, and GenericEqualityComparer<int>.Equals is `x == y` but for it.
        // IL2NATIVE_NO_EARLY_CLEANUPS=1: they go later, with the frames, as before)
        if (!s_noEarlyCleanups) { var withRegions = new System.Collections.Generic.List<LowFunction>(); foreach (var f in m.Functions) if (f.Body != null && f.ForwardTo == null && f.Body.Regions.Count > 1) withRegions.Add(f); Each(withRegions, f => CountPairs.EmptyCleanups(f.Body!)); }
        Forwards.ResolveForwards(m);
        Forwards.ForwardPureForwarders(m);
        // (identical bodies first: a merged function's call sites count as its callers)
        Forwards.MergeIdenticalBodies(m);
        Forwards.ResolveForwards(m);
        Step("forwarders, merge");
        Inliner.Run(m, Graph.MayThrow(m));
        Step("inline");
        // (the releases that name their object's class: the count's test and the class's destruction, LeafReleases.cs)
        LeafReleases.Run(m);
        Step("leaf releases");
        // Once more: a getter is a load and a return once its variable traffic is gone (the later rounds measure it so),
        // and small enough to inline only then; a function into which code went the first time may now call one small enough. Twice more: what
        // went into a function may itself call one small enough now, a getter that forwards to a helper whose body
        // folded to a constant once what it called went in (Unsafe.SizeOf<T>, merged with another function that
        // returns the same constant), and a branch on it then folds (ConstLocals); the helper may throw no more.
        var mayThrow = Graph.MayThrow(m);
        var again = Inliner.Run(m, mayThrow, tiny: true, fastPaths: true);
        for (int round = 0, n = again.Count; round < 2 && n > 0; round++)
        {
            if (!s_noConstLocals)
            {
                bool folded = false;
                foreach (var f in again)
                    if (f.Body != null && Graph.ConstLocals(f.Body)) { Graph.FoldConstBranches(f.Body); Inliner.Tidy(f.Body); folded = true; }
                if (folded) mayThrow = Graph.MayThrow(m);
            }
            var more = Inliner.Run(m, mayThrow, tiny: true);
            n = more.Count;
            again.UnionWith(more);
        }
        Step("inline again");
        // (the counts' common case written out in loops: RcFastPaths.cs)
        if (m.CountFastPaths) RcFastPaths.Run(m, m.UsesThreads);
        Step("count fast paths");
        Forwards.MergeIdenticalBodies(m);
        Forwards.ResolveForwards(m);
        Step("merge again");
        if (ShareConstants.StatsOn) ShareConstants.Stats(m, Graph.MayThrow(m), Environment.GetEnvironmentVariable("IL2NATIVE_SHARE_LEND") == "1");
        // (bodies that differ only in constants and in which of such bodies they call: one, the constants its last
        // parameters, ShareConstants.cs. First the groups of one frame name; then, over what is left, those whose names
        // differ: their members stay frames, which would keep a group of one name from going to its shared body directly)
        if (!ShareConstants.Off)
        {
            int n = ShareConstants.Run(m, Graph.MayThrow(m), false);
            int n2 = ShareConstants.NoLend ? 0 : ShareConstants.Run(m, Graph.MayThrow(m), true);
            if (ShareConstants.StatsOn) Console.Error.WriteLine($"share: {n} functions now call a shared body, then {n2} lend");
        }
        if (ShareConstants.WhyOn) ShareConstants.Why(m);
        Step("share constants");
        MemoryAndLoops(m, Step);
        // (the branches on what the passes above made constants: Rt.SingleThreaded, a size once T is known, a field
        // promoted to a variable; the code only the other side ran goes before the checks look at what is left)
        Each(m, f => ConstBranches.Run(f.Body!));
        Step("const branches");
        Checks(m, Step);
    }

    /// <summary>The checks the code has already made, taken out (in the order the back end ran them on its instructions
    /// before they moved here): a type's initialization and a null check that follow another on every path, then once
    /// more on the final bodies, the null checks left written out where they run often, and a load repeated across
    /// stores to other bytes.</summary>
    static void Checks(LowModule m, Action<string> step)
    {
        Each(m, f => InitChecks.Run(f));
        Each(m, f => NullChecks.Run(f));
        step("init checks, null checks");
        // (the checks of a type's initialization that the passes since brought next to each other)
        Each(m, f => InitChecks.Run(f));
        step("init checks again");
        // the copies and fills of constant size that are left become loads and stores
        Each(m, f => SmallBlocks.Run(f.Body!));
        step("small blocks");
        Each(m, f => NullChecks.Run(f));
        // the checks left, written out where they run often (IL2NATIVE_NO_NONNULL_INLINE=1: as calls, for measuring)
        NullChecks.ExpandAll(m);
        step("null checks again");
        // the stores of floats .NET's NaN (SPEC 8), then a load repeated across stores to other bytes of the same object
        // (after the NaN tests are in: the float a store stored is what a load there reads back)
        FloatStores.Run(m);
        step("float stores");
        Each(m, f => SameBaseLoads.Run(f, floats: true));
        step("same base loads");
        // the calls that never come back end their blocks (on the final bodies: what inlining and the checks left)
        NoReturn.Run(m);
        step("no return");
        // the counts of immortal objects and of null, and the constants the passes since made, computed
        foreach (var f in Bodies(m)) CountConstants.Run(f.Body!);
        step("count constants");
        // a conditional step without a branch
        foreach (var f in Bodies(m)) IfConvert.Run(f.Body!);
        step("if convert");
    }

    /// <summary>A pass that reads and changes one body only (its nodes, blocks and ids; of other functions only their names
    /// and signatures), on every body, on every core: LLVM's codegen runs its function passes so. The bodies are
    /// independent, so the module is the same. IL2NATIVE_NO_PARALLEL_LOW=1: on one thread.</summary>
    static void Each(LowModule m, Action<LowFunction> pass) => Each(Bodies(m).ToList(), pass);

    static void Each(System.Collections.Generic.List<LowFunction> fs, Action<LowFunction> pass)
    {
        if (s_noParallel || fs.Count < 64 || Environment.ProcessorCount < 2) { foreach (var f in fs) pass(f); return; }
        System.Threading.Tasks.Parallel.For(0, fs.Count, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 16) }, i => pass(fs[i]));
    }

    static readonly bool s_noEarlyCleanups = Environment.GetEnvironmentVariable("IL2NATIVE_NO_EARLY_CLEANUPS") == "1";
    static readonly bool s_noParallel = Environment.GetEnvironmentVariable("IL2NATIVE_NO_PARALLEL_LOW") == "1";

    static System.Collections.Generic.IEnumerable<LowFunction> Bodies(LowModule m)
    {
        foreach (var f in m.Functions) if (f.Body != null && f.ForwardTo == null && !f.IsImport) yield return f;
    }

    /// <summary>The passes over memory and loops, on the bodies the interprocedural passes left (in the order the back end
    /// ran them on its instructions before they moved here): the frames' slots in variables, then once more (what went
    /// into a function in the first round may now go into its callers, and their struct values stay in variables in turn).</summary>
    static void MemoryAndLoops(LowModule m, Action<string> step)
    {
        var promoted = FrameSlots.Run(m, Graph.MayThrow(m));
        // (the constants a struct's fields hold once they are variables: the compares on them fold)
        if (!s_noConstLocals)
            foreach (var f in promoted)
                if (Graph.ConstLocals(f.Body!)) { Graph.FoldConstBranches(f.Body!); Inliner.Tidy(f.Body!); }
        step("frame slots");
        // (the count pairs that cancel, the releases of variables still zero, the cleanup left with nothing to do: once the
        // frames are gone, a handler that only put the stack pointer back may be such)
        CountPairsAll(m);
        step("count pairs");
        Fresh.Run(m);
        step("fresh");
        FrameSlots.Run(m, Graph.MayThrow(m));
        step("frame slots again");
        // the loads a loop repeats (on the final bodies: the structs are in variables, the small helpers inlined), then a
        // static's reference read once before a loop that nothing in it can store to
        foreach (var f in m.Functions) if (f.Body != null && f.ForwardTo == null) LoopLoads.Run(f);
        step("loop loads");
        foreach (var f in m.Functions) if (f.Body != null && f.ForwardTo == null) StaticLoads.Run(f);
        step("static loads");
        CountPairsAll(m);
        step("count pairs again");
    }

    static void CountPairsAll(LowModule m)
    {
        foreach (var f in m.Functions) if (f.Body != null && f.ForwardTo == null) CountPairs.Run(f, m.UsesThreads);
    }

    static void Verify(LowModule m, string when)
    {
        int n = 0;
        foreach (var f in m.Functions)
        {
            if (f.IsImport || f.ForwardTo != null || f.Body == null) continue;
            if (LowVerifier.Check(f, m) is { } problem && n++ < 20) m.ValidationProblems.Add($"invalid low code (after {when}): {problem}");
        }
    }
}
