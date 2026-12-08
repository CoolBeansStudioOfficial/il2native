using System.Globalization;
using Il2Native.IL.Ir;
using Il2Native.IL.Opt;

namespace Il2Native.IL.Tests;

/// <summary>The middle end's passes over the whole program in the low stage (IL/Opt): small low modules written in the
/// text form, each pass run on them, the bodies checked against the low stage's rules (LowVerifier) and for the shape the
/// pass gives them, and the modules compiled by the WASM back end and run under node against expected results
/// (LowBackEndChecks.RunModule), so that what a pass changed computes what it did before.</summary>
static class LowPassesChecks
{
    public static void Run(Checks c)
    {
        c.Section("low passes: forwarders and the merge of identical bodies");
        Forwarders(c);
        Merge(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = ForwardModule(); Forwards.ForwardPureForwarders(m); Forwards.MergeIdenticalBodies(m); Forwards.ResolveForwards(m); return (m, calls); });
        c.Section("low passes: the inliner");
        Inline(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = InlineModule(); Inliner.Run(m, Graph.MayThrow(m)); return (m, calls); });
        c.Section("low passes: a fast path's test and value where it is called");
        FastPath(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = FastPathModule(); Inliner.Run(m, Graph.MayThrow(m), tiny: true, fastPaths: true); return (m, calls); });
        c.Section("low passes: a variable that holds one constant, a branch on a constant");
        ConstLocals(c);
        c.Section("low passes: the counts' common case written out in loops");
        CountFastPaths(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = CountModule(); RcFastPaths.Run(m, threads: false); return (m, calls); });
        c.Section("low passes: the releases that name their object's class");
        LeafRelease(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = LeafModule(); LeafReleases.Run(m); return (m, calls); });
        c.Section("low passes: bodies that differ only in constants share one");
        Share(c);
        LowBackEndChecks.RunModule(c, () => { var (m, calls) = ShareModule(); ShareConstants.Run(m, Graph.MayThrow(m), false); ShareConstants.Run(m, Graph.MayThrow(m), true); return (m, calls); }, debug: false);
    }

    static LowFunction Fn(LowModule m, string text, bool export = false)
    {
        var f = LowText.Parse(text, m);
        f.Order = m.Functions.Count + 1;
        m.Functions.Add(f);
        if (export) f.Exports.Add(f.Name);
        return f;
    }

    static LowFunction Get(LowModule m, string name) => m.Functions.First(f => f.Name == name);

    static void Valid(Checks c, LowModule m, string when)
    {
        foreach (var f in m.Functions)
            if (f.Body != null && f.ForwardTo == null && LowVerifier.Check(f, m) is { } problem) c.True($"valid after {when}: {problem}", false);
    }

    static IEnumerable<Node> Calls(LowFunction f, string callee) => f.Body!.Nodes().Where(n => n.Op == Opc.Call && n.X is LowFunction g && g.Name == callee);

    static string S(int v) => v.ToString(CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ forwarders, merge

    static (LowModule, List<(string, double[], string)>) ForwardModule()
    {
        var m = new LowModule();
        Fn(m, """
            func $twice (i32) -> (i32)
              import env twice
            """);
        Fn(m, """
            func $target (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = lo I32Sub v0 v1
              ret v2
            """);
        // (a forwarder as lowering writes it: its parameters stored and read back, a chain of blocks)
        Fn(m, """
            func $fwd (i32 i32) -> (i32)
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              varst 0 v0
              varst 1 v1
              br b1
            b1 in r0 preds(b0):
              v2:i32 = varld 0
              v3:i32 = varld 1
              v4:i32 = call $target v2 v3
              ret v4
            """);
        // (the arguments swapped: no forwarder)
        Fn(m, """
            func $swapped (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = call $target v1 v0
              ret v2
            """);
        // two bodies that are the same code (their positions differ: they are no frames)
        foreach (var name in new[] { "twin1", "twin2" })
            Fn(m, $$"""
                func ${{name}} (i32) -> (i32)
                b0 in r0:
                  v0:i32 = arg 0
                  v1:i32 = const 7
                  v2:i32 = lo I32Mul v0 v1
                  ret v2
                """);
        foreach (var n in Get(m, "twin2").Body!.Nodes()) n.Pos = 3;
        // the same code in frames of a trace (an import may throw): of two frame names two functions; of one name and
        // the same positions, one
        foreach (var (name, frame) in new[] { ("frame1", "A.M"), ("frame2", "B.M"), ("frame3", "A.M") })
        {
            var f = Fn(m, $$"""
                func ${{name}} (i32) -> (i32)
                b0 in r0:
                  v0:i32 = arg 0
                  v1:i32 = call $twice v0
                  v2:i32 = const 1
                  v3:i32 = lo I32Add v1 v2
                  ret v3
                """);
            f.FrameName = frame;
        }
        Fn(m, """
            func $caller (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = call $fwd v0 v1
              v3:i32 = call $swapped v0 v1
              v4:i32 = const 100
              v5:i32 = lo I32Mul v2 v4
              v6:i32 = lo I32Add v5 v3
              v7:i32 = call $twin1 v0
              v8:i32 = call $twin2 v1
              v9:i32 = lo I32Add v7 v8
              v10:i32 = const 1000
              v11:i32 = lo I32Mul v9 v10
              v12:i32 = lo I32Add v11 v6
              ret v12
            """, export: true);
        Fn(m, """
            func $frames (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = call $frame1 v0
              v2:i32 = call $frame2 v0
              v3:i32 = call $frame3 v0
              v4:i32 = lo I32Add v1 v2
              v5:i32 = lo I32Add v4 v3
              ret v5
            """, export: true);
        static int Caller(int a, int b) => (a * 7 + b * 7) * 1000 + (a - b) * 100 + (b - a);
        return (m, [("caller", [7, 3], S(Caller(7, 3))), ("caller", [-2, 5], S(Caller(-2, 5))), ("frames", [4], S(3 * (2 * 4 + 1)))]);
    }

    static void Forwarders(Checks c)
    {
        var (m, _) = ForwardModule();
        int n = Forwards.ForwardPureForwarders(m);
        Forwards.ResolveForwards(m);
        Valid(c, m, "forwarders");
        c.True("a function that passes its arguments on in order forwards to its callee", Get(m, "fwd").ForwardTo == Get(m, "target") && Get(m, "fwd").Body == null);
        c.True("one that swaps them does not", Get(m, "swapped").ForwardTo == null);
        c.Eq("forwarders made", n, 1);
        c.True("the caller calls the target", Calls(Get(m, "caller"), "target").Count() == 1 && !Calls(Get(m, "caller"), "fwd").Any());
        c.True("PureForwardTarget on the swapped one", Forwards.PureForwardTarget(Get(m, "swapped")) == null);
    }

    static void Merge(Checks c)
    {
        var (m, _) = ForwardModule();
        int n = Forwards.MergeIdenticalBodies(m);
        Valid(c, m, "merge");
        c.True("two bodies that are the same code merge (positions apart, no frames)", Get(m, "twin2").ForwardTo == Get(m, "twin1"));
        c.True("frames of two names stay apart", Get(m, "frame2").ForwardTo == null && Get(m, "frame1").ForwardTo == null);
        c.True("frames of one name and the same positions merge", Get(m, "frame3").ForwardTo == Get(m, "frame1"));
        c.True("the callers call what stays", Calls(Get(m, "caller"), "twin1").Count() == 2 && Calls(Get(m, "frames"), "frame1").Count() == 2);
        c.Eq("functions merged", n, 2);
        c.True("an exported function is not merged", Get(m, "caller").ForwardTo == null);
    }

    // ------------------------------------------------------------------ inliner

    static (LowModule, List<(string, double[], string)>) InlineModule()
    {
        var m = new LowModule();
        m.Tags.Add(new LowTag("exc", new LowSig([VK.I32], [])));
        Fn(m, """
            func $add3 (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 3
              v2:i32 = lo I32Add v0 v1
              ret v2
            """);
        // two returns: the value through a variable
        Fn(m, """
            func $absdiff (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = lo I32LtS v0 v1
              brif v2 b1 b2
            b1 in r0 preds(b0):
              v3:i32 = lo I32Sub v1 v0
              ret v3
            b2 in r0 preds(b0):
              v4:i32 = lo I32Sub v0 v1
              ret v4
            """);
        // a variable read where it may be unwritten: zero on each entry, also in a loop
        Fn(m, """
            func $pick (i32) -> (i32)
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = varld 0
              brif v1 b1 b2
            b1 in r0 preds(b0):
              v2:i32 = const 5
              varst 1 v2
              br b2
            b2 in r0 preds(b0,b1):
              v3:i32 = varld 1
              ret v3
            """);
        // a parameter the callee writes: a variable of its own in the copy
        Fn(m, """
            func $bump (i32) -> (i32)
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = varld 0
              v2:i32 = const 10
              v3:i32 = lo I32Mul v1 v2
              varst 0 v3
              v4:i32 = varld 0
              ret v4
            """);
        // it throws: it stays a call
        Fn(m, """
            func $thrower (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v2:i32 = const 150
              v3:i32 = lo I32GtS v0 v2
              brif v3 b1 b2
            b1 in r0 preds(b0):
              throw $exc v0
            b2 in r0 preds(b0):
              v1:i32 = const 1
              ret v1
            """);
        // the same, marked AggressiveInlining: in
        Fn(m, """
            func $hinted (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 100
              v2:i32 = lo I32GtS v0 v1
              brif v2 b1 b2
            b1 in r0 preds(b0):
              throw $exc v0
            b2 in r0 preds(b0):
              v3:i32 = const 2
              v4:i32 = lo I32Mul v0 v3
              ret v4
            """).InlineHint = true;
        Fn(m, """
            func $nothing (i32) -> ()
            b0 in r0:
              v0:i32 = arg 0
              ret
            """);
        Fn(m, """
            func $user (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = call $add3 v0
              v3:i32 = call $absdiff v0 v1
              v4:i32 = call $absdiff v1 v0
              call $nothing v0
              v5:i32 = lo I32Add v2 v3
              v6:i32 = lo I32Add v5 v4
              v7:i32 = call $bump v6
              ret v7
            """, export: true);
        Fn(m, """
            func $looper (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 0
              br b1
            b1 in r0 preds(b0,b2):
              v2:i32 = phi v1 v5
              v3:i32 = phi v1 v6
              v4:i32 = lo I32LtS v2 v0
              brif v4 b2 b3
            b2 in r0 preds(b1):
              v7:i32 = const 1
              v8:i32 = lo I32And v2 v7
              v9:i32 = call $pick v8
              v6:i32 = lo I32Add v3 v9
              v5:i32 = lo I32Add v2 v7
              br b1
            b3 in r0 preds(b1):
              ret v3
            """, export: true);
        Fn(m, """
            func $guarded (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = call $thrower v0
              v2:i32 = call $hinted v0
              v3:i32 = lo I32Add v1 v2
              ret v3
            """, export: true);
        static int User(int a, int b) => (a + 3 + Math.Abs(a - b) * 2) * 10;
        static int Looper(int n) { int s = 0; for (int i = 0; i < n; i++) s += (i & 1) != 0 ? 5 : 0; return s; }
        return (m, [("user", [4, 9], S(User(4, 9))), ("user", [9, 4], S(User(9, 4))), ("looper", [0], "0"), ("looper", [7], S(Looper(7))),
            ("looper", [10], S(Looper(10))), ("guarded", [0], "1"), ("guarded", [5], "11"), ("guarded", [120], "throw"), ("guarded", [200], "throw")]);
    }

    static void Inline(Checks c)
    {
        var (m, _) = InlineModule();
        var user = Get(m, "user");
        // (a call in an inlined scope: the copy's nodes are in it too)
        int scope = m.InlineScope(0, Get(m, "add3"), 0);
        Calls(user, "add3").Single().Scope = scope;
        var changed = Inliner.Run(m, Graph.MayThrow(m));
        Valid(c, m, "inlining");
        c.True("the callees that cannot throw went into the caller", !user.Body!.Nodes().Any(n => n.Op == Opc.Call));
        c.True("the copy of a call in a scope is in that scope", user.Body.Nodes().Any(n => n.Op == Opc.Lo && n.L == LOp.I32Add && n.Scope == scope));
        c.True("a callee that can throw stays a call", Calls(Get(m, "guarded"), "thrower").Count() == 1);
        c.True("one marked AggressiveInlining goes in", !Calls(Get(m, "guarded"), "hinted").Any() && Get(m, "guarded").Body!.Nodes().Any(n => n.Op == Opc.Throw));
        c.True("into a loop, its variable reset on each entry", !Calls(Get(m, "looper"), "pick").Any());
        c.True("the changed functions", changed.SetEquals([user, Get(m, "looper"), Get(m, "guarded")]));
        c.Eq("the size of add3 in nodes", Inliner.Size(Get(m, "add3").Body!), 3);

        // a call in a try whose value a handler reads: the value goes through a variable (the handler is reached
        // from before any block of the try: LowVerifier.Dominators, Graph.SpillTryExits), and both calls go in
        var (m2, _) = InlineModule();
        Fn(m2, """
            func $tryuser (i32) -> (i32)
              region r1 try in r0
              region r2 catch of r1 tag $exc in r0
            b0 in r0:
              v0:i32 = arg 0
              br b1
            b1 in r1 preds(b0):
              v1:i32 = call $add3 v0
              v5:i32 = call $absdiff v1 v0
              v2:i32 = call $thrower v5
              ret v2
            b2 in r2:
              v3:i32 = catch 0
              v4:i32 = lo I32Add v3 v1
              ret v4
            """, export: true);
        c.True("in a try: the handler's read of the try's value is not dominated as it stands", LowVerifier.Check(Get(m2, "tryuser"), m2) is { } tp && tp.Contains("does not dominate"));
        c.True("in a try: the value the handler reads goes through a variable", Graph.SpillTryExits(Get(m2, "tryuser").Body!));
        Valid(c, m2, "the spill in a try");
        Inliner.Run(m2, Graph.MayThrow(m2));
        Valid(c, m2, "inlining in a try");
        c.True("in a try: both calls go in, the one whose value the handler reads too", !Calls(Get(m2, "tryuser"), "add3").Any() && !Calls(Get(m2, "tryuser"), "absdiff").Any());
    }

    static (LowModule, List<(string, double[], string)>) FastPathModule()
    {
        var m = new LowModule();
        Fn(m, """
            func $twice (i32) -> (i32)
              import env twice
            """);
        // `_x ?? Make()`: the value made once, by a call
        Fn(m, """
            func $Lazy.get_Value (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = lo I32Load v0 +0 align 2
              v2:i32 = lo I32Eqz v1
              brif v2 b1 b2
            b1 in r0 preds(b0):
              v3:i32 = call $twice v0
              lo I32Store v0 v3 +0 align 2
              br b2
            b2 in r0 preds(b0,b1):
              v4:i32 = lo I32Load v0 +0 align 2
              ret v4
            """);
        Fn(m, """
            func $useLazy (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = call $Lazy.get_Value v0
              v2:i32 = call $Lazy.get_Value v0
              v3:i32 = call $Lazy.get_Value v0
              v4:i32 = lo I32Add v1 v2
              v5:i32 = lo I32Add v4 v3
              ret v5
            """, export: true);
        return (m, [("useLazy", [1024], "6144"), ("useLazy", [1024], "6144"), ("useLazy", [2048], "12288")]);
    }

    static void FastPath(Checks c)
    {
        var (m, _) = FastPathModule();
        var g = Get(m, "Lazy.get_Value");
        c.True("the getter has a fast path", Inliner.FastPathIf(g) != null);
        c.True("a function of the runtime has none", Inliner.FastPathIf(new LowFunction("rt.x", g.Sig) { Body = g.Body }) == null);
        Inliner.Run(m, Graph.MayThrow(m), tiny: true, fastPaths: true);
        Valid(c, m, "fast paths");
        var u = Get(m, "useLazy");
        c.True("each call has the test where it is, and the call on the other way", Calls(u, "Lazy.get_Value").Count() == 3 && u.Body!.Nodes().Count(n => n.Op == Opc.BrIf) == 3);
    }

    static void ConstLocals(Checks c)
    {
        var m = new LowModule();
        var f = Fn(m, """
            func $k (i32) -> (i32)
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = const 0
              varst 1 v1
              v2:i32 = const 7
              varst 1 v2
              br b1
            b1 in r0 preds(b0):
              v3:i32 = varld 1
              brif v3 b2 b3
            b2 in r0 preds(b1):
              v4:i32 = varld 0
              ret v4
            b3 in r0 preds(b1):
              v5:i32 = const -1
              ret v5
            """, export: true);
        c.True("a variable that holds 7 wherever it is read reads 7", Graph.ConstLocals(f.Body!));
        c.True("the branch on it folds", Graph.FoldConstBranches(f.Body!));
        Inliner.Tidy(f.Body!);
        Valid(c, m, "const locals");
        c.True("one block is left, which returns the parameter", f.Body!.Blocks.Count == 1 && f.Body.Blocks[0].Term is { Op: Opc.Ret } t && t.A[0].Op is Opc.VarLd or Opc.Arg);
        // a variable written in a loop after its first value: not one constant
        var g = Fn(m, """
            func $loopk (i32) -> (i32)
              var i32
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 1
              varst 0 v1
              br b1
            b1 in r0 preds(b0,b1):
              v2:i32 = varld 0
              v3:i32 = const 2
              varst 0 v3
              brif v2 b1 b2
            b2 in r0 preds(b1):
              ret v2
            """, export: true);
        c.True("a variable stored again in a loop is left alone", !Graph.ConstLocals(g.Body!));
        // a getter as lowering writes it: its variable traffic within the block goes
        var h = Fn(m, """
            func $getter (i32) -> (i32)
              var i32
              var i32
            b0 in r0:
              v0:i32 = arg 0
              varst 0 v0
              v1:i32 = varld 0
              v2:i32 = lo I32Load v1 +12 align 2
              varst 1 v2
              v3:i32 = varld 1
              ret v3
            """, export: true);
        c.True("a read after a store in its block is the value stored", Graph.ForwardStores(h.Body!));
        Graph.RemoveDead(h.Body!);
        Graph.CompactVars(h.Body!);
        Valid(c, m, "forwarded stores");
        c.Eq("the getter is its load and its return", Inliner.Size(h.Body!), 2);
        c.Eq("its variables beyond the parameter are gone", h.Body!.Vars.Count, 1);
    }

    // ------------------------------------------------------------------ count fast paths

    static (LowModule, List<(string, double[], string)>) CountModule()
    {
        var m = new LowModule { UsesThreads = false };
        Fn(m, """
            func $rt.destroy (i32) -> ()
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 99
              lo I32Store v0 v1 +4 align 2
              ret
            """);
        Fn(m, """
            func $rt.retain (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              brif v0 b1 b2
            b1 in r0 preds(b0):
              v1:i32 = lo I32Load v0 +0 align 2
              v2:i32 = const 1
              v3:i32 = lo I32Add v1 v2
              lo I32Store v0 v3 +0 align 2
              br b2
            b2 in r0 preds(b0,b1):
              ret v0
            """);
        Fn(m, """
            func $rt.release (i32) -> ()
            b0 in r0:
              v0:i32 = arg 0
              brif v0 b1 b4
            b1 in r0 preds(b0):
              v1:i32 = lo I32Load v0 +0 align 2
              v2:i32 = const 1
              v3:i32 = lo I32Eq v1 v2
              brif v3 b2 b3
            b2 in r0 preds(b1):
              v4:i32 = const 0
              lo I32Store v0 v4 +0 align 2
              call $rt.destroy v0
              br b4
            b3 in r0 preds(b1):
              v5:i32 = lo I32Sub v1 v2
              lo I32Store v0 v5 +0 align 2
              br b4
            b4 in r0 preds(b0,b2,b3):
              ret
            """);
        Fn(m, """
            func $init (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              lo I32Store v0 v1 +0 align 2
              v2:i32 = const 0
              lo I32Store v0 v2 +4 align 2
              ret v2
            """, export: true);
        // n times a retain and a release in a loop, then one more release (outside: a call)
        Fn(m, """
            func $churn (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = const 0
              br b1
            b1 in r0 preds(b0,b2):
              v3:i32 = phi v2 v6
              v4:i32 = lo I32LtS v3 v1
              brif v4 b2 b3
            b2 in r0 preds(b1):
              v5:i32 = call $rt.retain v0
              call $rt.release v5
              v7:i32 = const 1
              v6:i32 = lo I32Add v3 v7
              br b1
            b3 in r0 preds(b1):
              call $rt.release v0
              v8:i32 = lo I32Load v0 +0 align 2
              v9:i32 = const 1000
              v10:i32 = lo I32Mul v8 v9
              v11:i32 = lo I32Load v0 +4 align 2
              v12:i32 = lo I32Add v10 v11
              ret v12
            """, export: true);
        // (a count of 1: each release in the loop leaves 1, the one after it 0 and destroys; of 3, 2 is left; null is no
        // object, its word at 0 untouched)
        return (m, [("init", [2048, 1], "0"), ("churn", [2048, 5], "99"), ("init", [4096, 3], "0"), ("churn", [4096, 4], "2000"), ("churn", [0, 3], "0")]);
    }

    static void CountFastPaths(Checks c)
    {
        var (m, _) = CountModule();
        RcFastPaths.Run(m, threads: false);
        Valid(c, m, "count fast paths");
        var f = Get(m, "churn");
        c.True("the loop's retain and release have their tests (above 0, above 1)", f.Body!.Nodes().Count(n => n.Op == Opc.Lo && n.L == LOp.I32GtS) == 2);
        c.True("the release of the last reference destroys in place", Calls(f, "rt.destroy").Count() == 1);
        c.True("the calls stay for the other cases, and the release after the loop is a call", Calls(f, "rt.retain").Count() == 1 && Calls(f, "rt.release").Count() == 2);
        c.True("rt.retain itself is left alone", !Calls(Get(m, "rt.retain"), "rt.retain").Any());
    }

    // ------------------------------------------------------------------ leaf releases

    static (LowModule, List<(string, double[], string)>) LeafModule()
    {
        var m = new LowModule { UsesThreads = false };
        Fn(m, """
            func $rt.release (i32) -> ()
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = const 999
              lo I32Store v0 v1 +4 align 2
              ret
            """);
        Fn(m, """
            func $Il2Native.Runtime.Rt.FreeObject (i32 i32) -> ()
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = const 55
              lo I32Store v0 v2 +8 align 2
              ret
            """);
        Fn(m, """
            func $Il2Native.Runtime.Rt.FreeFixed (i32 i32) -> ()
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              lo I32Store v0 v1 +8 align 2
              ret
            """);
        // (the destruction of a leaf's object: it only frees it, a size of 10 bytes rounded to 12 for the fixed free)
        var destroy = Fn(m, """
            func $destroyLeaf (i32) -> ()
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = lo I32Load v0 +4 align 2
              v2:i32 = const 10
              call $Il2Native.Runtime.Rt.FreeObject v0 v2
              ret
            """);
        destroy.Name = "destroy Leaf";
        Fn(m, """
            func $init (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              lo I32Store v0 v1 +0 align 2
              v2:i32 = const 0
              lo I32Store v0 v2 +4 align 2
              lo I32Store v0 v2 +8 align 2
              ret v2
            """, export: true);
        Fn(m, """
            func $kill (i32 i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = arg 1
              v2:i32 = const 0
              br b1
            b1 in r0 preds(b0,b2):
              v3:i32 = phi v2 v6
              v4:i32 = lo I32LtS v3 v1
              brif v4 b2 b3
            b2 in r0 preds(b1):
              call $rt.release v0
              v7:i32 = const 1
              v6:i32 = lo I32Add v3 v7
              br b1
            b3 in r0 preds(b1):
              v8:i32 = lo I32Load v0 +4 align 2
              v9:i32 = const 1000
              v10:i32 = lo I32Mul v8 v9
              v11:i32 = lo I32Load v0 +8 align 2
              v12:i32 = lo I32Add v10 v11
              v13:i32 = lo I32Load v0 +0 align 2
              v14:i32 = const 1000000
              v15:i32 = lo I32Mul v13 v14
              v16:i32 = lo I32Add v12 v15
              ret v16
            """, export: true);
        Fn(m, """
            func $once (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              call $rt.release v0
              v8:i32 = lo I32Load v0 +4 align 2
              v9:i32 = const 1000
              v10:i32 = lo I32Mul v8 v9
              v11:i32 = lo I32Load v0 +8 align 2
              v12:i32 = lo I32Add v10 v11
              ret v12
            """, export: true);
        // (the releases name the class of type id 5: the call's I is the id plus one)
        foreach (var f in m.Functions) if (f.Body != null) foreach (var n in f.Body.Nodes()) if (n.Op == Opc.Call && n.X is LowFunction { Name: "rt.release" }) n.I = 6;
        m.ReleaseFn = Get(m, "rt.release");
        m.FreeFn = Get(m, "Il2Native.Runtime.Rt.FreeObject");
        m.FreeFixedFn = Get(m, "Il2Native.Runtime.Rt.FreeFixed");
        m.LeafDestroy = id => id == 5 ? destroy : null;
        // (a count of 3 released twice in the loop: 1 left; of 2: destroyed in place, the free of the fixed size; once,
        // outside a loop: the class's release function, which calls the destruction)
        return (m, [("init", [1024, 3], "0"), ("kill", [1024, 2], "1000000"), ("init", [2048, 2], "0"), ("kill", [2048, 2], "12"),
            ("init", [4096, 1], "0"), ("once", [4096], "55"), ("init", [8192, -1], "0"), ("kill", [8192, 3], "-1000000"), ("kill", [0, 2], "0")]);
    }

    static void LeafRelease(Checks c)
    {
        var (m, _) = LeafModule();
        var changed = LeafReleases.Run(m);
        Valid(c, m, "leaf releases");
        var kill = Get(m, "kill");
        c.True("in a loop: the count's test and the destruction written out, its free of a known size the fixed one",
            !Calls(kill, "rt.release").Any() && Calls(kill, "Il2Native.Runtime.Rt.FreeFixed").Count() == 1 && !Calls(kill, "destroy Leaf").Any());
        c.True("outside a loop: the class's release function", Calls(Get(m, "once"), "rt.release of destroy Leaf").Count() == 1);
        c.True("that function calls the destruction", Calls(Get(m, "rt.release of destroy Leaf"), "destroy Leaf").Count() == 1);
        c.True("the changed functions", changed.SetEquals([kill, Get(m, "once")]));
    }

    // ------------------------------------------------------------------ share constants

    /// <summary>A body of a few dozen nodes over its parameter, with one constant k in it and a call of callee (or none).</summary>
    static string Member(string name, int k, string? callee = null, string ret = "(i32)")
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"func ${name} (i32) -> {ret}\nb0 in r0:\n  v0:i32 = arg 0\n  v1:i32 = const {k}\n  v2:i32 = lo I32Add v0 v1\n");
        int last = 2;
        for (int i = 0; i < 12; i++)
        {
            sb.Append($"  v{100 + i}:i32 = const {i + 3}\n  v{200 + i}:i32 = lo I32Mul v{last} v{100 + i}\n  v{300 + i}:i32 = lo I32Xor v{200 + i} v0\n");
            last = 300 + i;
        }
        if (callee != null) { sb.Append($"  v400:i32 = call ${callee} v{last}\n"); last = 400; }
        sb.Append($"  ret v{last}\n");
        return sb.ToString();
    }

    static int MemberValue(int x, int k, Func<int, int>? callee = null)
    {
        int v = x + k;
        for (int i = 0; i < 12; i++) v = v * (i + 3) ^ x;
        return callee == null ? v : callee(v);
    }

    static (LowModule, List<(string, double[], string)>) ShareModule()
    {
        var m = new LowModule();
        Fn(m, """
            func $twice (i32) -> (i32)
              import env twice
            """);
        // a group of three that differ in one constant
        foreach (var (n, k) in new[] { ("fa", 100), ("fb", 200), ("fc", 300) }) Fn(m, Member(n, k));
        // a group whose members call members of the first, each another
        foreach (var (n, k, callee) in new[] { ("ga", 7, "fa"), ("gb", 7, "fb"), ("gc", 9, "fc") }) Fn(m, Member(n, k, callee));
        // frames of a trace of different names (they call an import, which may throw): each stays a frame that lends
        foreach (var (n, k, frame) in new[] { ("ha", 1, "H.A"), ("hb", 2, "H.B"), ("hc", 3, "H.C") }) Fn(m, Member(n, k, "twice")).FrameName = frame;
        Fn(m, """
            func $all (i32) -> (i32)
            b0 in r0:
              v0:i32 = arg 0
              v1:i32 = call $fa v0
              v2:i32 = call $fb v0
              v3:i32 = call $fc v0
              v4:i32 = call $ga v0
              v5:i32 = call $gb v0
              v6:i32 = call $gc v0
              v7:i32 = call $ha v0
              v8:i32 = call $hb v0
              v9:i32 = call $hc v0
              v10:i32 = lo I32Xor v1 v2
              v11:i32 = lo I32Xor v10 v3
              v12:i32 = lo I32Xor v11 v4
              v13:i32 = lo I32Xor v12 v5
              v14:i32 = lo I32Xor v13 v6
              v15:i32 = lo I32Xor v14 v7
              v16:i32 = lo I32Xor v15 v8
              v17:i32 = lo I32Xor v16 v9
              ret v17
            """, export: true);
        static int All(int x)
        {
            int F(int v, int k) => MemberValue(v, k);
            int r = F(x, 100) ^ F(x, 200) ^ F(x, 300);
            r ^= MemberValue(x, 7, v => F(v, 100)) ^ MemberValue(x, 7, v => F(v, 200)) ^ MemberValue(x, 9, v => F(v, 300));
            r ^= MemberValue(x, 1, v => 2 * v) ^ MemberValue(x, 2, v => 2 * v) ^ MemberValue(x, 3, v => 2 * v);
            return r;
        }
        return (m, [("all", [5], S(All(5))), ("all", [-77], S(All(-77)))]);
    }

    static void Share(Checks c)
    {
        var (m, _) = ShareModule();
        int n = ShareConstants.Run(m, Graph.MayThrow(m), false);
        int n2 = ShareConstants.Run(m, Graph.MayThrow(m), true);
        Valid(c, m, "share constants");
        c.Eq("members made stubs (two groups of one name, then one that lends)", (n, n2), (6, 3));
        var sf = m.Functions.FirstOrDefault(f => f.Name == "shared fa");
        var sg = m.Functions.FirstOrDefault(f => f.Name == "shared ga");
        var sh = m.Functions.FirstOrDefault(f => f.Name == "shared ha");
        c.True("the shared bodies, the differing constants their last parameters", sf?.Sig.Params.Length == 2 && sg?.Sig.Params.Length == 3 && sh?.Sig.Params.Length == 2);
        c.True("a group calling a group calls its shared body with the callee's constant", sg != null && Calls(sg, "shared fa").Count() == 1);
        c.True("a member is a stub that passes its constant", Get(m, "fb").Body!.Blocks.Count == 1 && Calls(Get(m, "fb"), "shared fa").Count() == 1 && Get(m, "fb").Body!.Nodes().Any(x => x.Op == Opc.Const && x.I == 200));
        var all = Get(m, "all");
        c.True("callers of a group of one name call the shared body", Calls(all, "shared fa").Count() == 3 && Calls(all, "shared ga").Count() == 3 && !Calls(all, "fa").Any());
        c.True("callers of frames that lend call the frames, which keep their names", Calls(all, "ha").Count() == 1 && Get(m, "ha").FrameName == "H.A" && sh is { LendsLines: true, FrameName: null });
    }
}
