#nullable enable
using System;
using Il2Native.IL.Ir;
using Il2Native.IL.Opt;

namespace Il2Native.IL.Lower;

/// <summary>The middle end's passes over the whole program in the IR's low stage, before the back end gets it (SPEC 2:
/// every target-independent optimization is the middle end's). Each pass has its IL2NATIVE_NO_* switch.</summary>
static class LowPasses
{
    static readonly bool s_times = Environment.GetEnvironmentVariable("IL2NATIVE_TIMES") == "1";
    static readonly bool s_noConstLocals = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CONST_LOCALS") == "1";
    /// <summary>IL2NATIVE_NO_FORWARD_STORES=1: the variables' reads within a block stay reads (Graph.ForwardStores).</summary>
    static readonly bool s_noForwardStores = Environment.GetEnvironmentVariable("IL2NATIVE_NO_FORWARD_STORES") == "1";
    static readonly bool s_validate = Environment.GetEnvironmentVariable("IL2NATIVE_VALIDATE") == "1";

    public static void Run(LowModule m)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Step(string what)
        {
            if (s_validate) Verify(m, what);
            if (s_times) { Console.Error.WriteLine($"      {clock.ElapsedMilliseconds,6} ms  low passes: {what}"); clock.Restart(); }
        }
        // (the chains of blocks lowering leaves, one block each: the shapes the passes look for, a fast path's test
        // ending its entry block, are then where they look)
        foreach (var f in m.Functions) if (f.Body != null && f.ForwardTo == null) Graph.Simplify(f.Body);
        Forwards.ResolveForwards(m);
        Forwards.ForwardPureForwarders(m);
        // (identical bodies first: a merged function's call sites count as its callers)
        Forwards.MergeIdenticalBodies(m);
        Forwards.ResolveForwards(m);
        Step("forwarders, merge");
        Inliner.Run(m, Graph.MayThrow(m));
        Step("inline");
        // Once more: a getter is a load and a return only once its variable traffic is gone, and small enough to inline
        // only then; a function into which code went the first time may now call one small enough. Twice more: what
        // went into a function may itself call one small enough now, a getter that forwards to a helper whose body
        // folded to a constant once what it called went in (Unsafe.SizeOf<T>, merged with another function that
        // returns the same constant), and a branch on it then folds (ConstLocals); the helper may throw no more.
        // (the variable traffic lowering writes taken out within each block of the small functions, as the back end's
        // locals pass would: a getter is then the load and the return it is, and the later rounds see its size. Only
        // the functions those rounds could take: over every function the back end's own locals do better, by 0.5%)
        if (!s_noForwardStores)
            foreach (var f in m.Functions)
                if (f.Body != null && f.ForwardTo == null && Inliner.Size(f.Body) <= 64 && Graph.ForwardStores(f.Body)) { Graph.RemoveDead(f.Body); Graph.CompactVars(f.Body); }
        Step("variables");
        // (the releases that name their object's class: the count's test and the class's destruction, LeafReleases.cs)
        LeafReleases.Run(m);
        Step("leaf releases");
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
