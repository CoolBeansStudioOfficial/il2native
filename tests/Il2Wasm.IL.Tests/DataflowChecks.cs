using Il2Wasm.IL.Reach;
using Il2Wasm.IL.Reach.Dataflow;

namespace Il2Wasm.IL.Tests;

/// <summary>The whole-program fixed point's engine (Reach/Dataflow/Engine.cs, docs/design/SHIFT-6.md 2) on small graphs
/// made of text nodes, with no program: the shapes that the rounds could not handle and the engine's own guarantees.
/// <list type="bullet">
/// <item>a web entered only through a fact its own code produces is never marked (SIZE-HELLO.md 9's formatting web);</item>
/// <item>a chain of twelve facts, one per callee, settles in one run (the rounds needed one round per link);</item>
/// <item>a conditional dependency (a slot used and a type constructed) is marked whichever comes first, and not at all
/// when the type is never constructed;</item>
/// <item>a fact that keeps descending is widened, so the run ends;</item>
/// <item>the check finds a source that is not monotone;</item>
/// <item>the same graph gives the same nodes, ids and edges twice.</item>
/// </list></summary>
static class DataflowChecks
{
    /// <summary>A source from a function per node key.</summary>
    sealed class Fn(Func<string, IFactView, IDepSink, bool> f) : IDependencySource
    {
        public bool Handles(DepNode n) => n is KeyNode;
        public void Dependencies(DepNode n, IFactView facts, IDepSink sink) => f(((KeyNode)n).Key, facts, sink);
    }

    static KeyNode K(string s) => new(s);
    static EngineOptions Checked => new() { Check = true };
    static Cell Arg(string m, int i = 0) => new('a', m, i);
    static Cell Ret(string m) => new('r', m);

    public static void Run(Checks c)
    {
        c.Section("dataflow engine");

        // (Main writes 42; Write throws when its argument can be negative; the throw formats its value by calling Write with
        // an unknown int. Under rounds the throw is reached in round one and keeps itself: here it is never entered.)
        var web = new Fn((k, f, s) =>
        {
            switch (k)
            {
                case "Main": s.Static(K("Write"), "call"); s.Contribute(Arg("Write"), Val.Of(42)); break;
                case "Write":
                    // (Top: no call seen yet, so nothing is negative yet; a source reads Top as the optimistic end)
                    var a = f.Value(Arg("Write"));
                    if (a.State != Val.S.Top && (!a.IsInt(out long lo, out _) || lo < 0)) s.Static(K("Throw"), "negative");
                    break;
                case "Throw": s.Static(K("Write"), "format"); s.Contribute(Arg("Write"), Val.Bottom); break;
            }
            return true;
        });
        var e = new Engine([web], Checked);
        e.Root(K("Main"), "entry");
        var r = e.Run();
        c.True("750 a web entered only through its own fact is not marked", r.IsMarked(K("Write")) && !r.IsMarked(K("Throw")));
        c.Eq("750 the argument stays the constant", r.Value(Arg("Write")).ToString(), "42");

        // (the same web entered from outside: a real negative call reaches the throw)
        var e2 = new Engine([web], Checked);
        e2.Root(K("Main"), "entry");
        e2.Root(K("Throw"), "a real caller");
        c.True("750 the web entered from outside is marked", e2.Run().IsMarked(K("Throw")));

        // (C0 returns 7; Ci returns what C(i-1) returns; Check calls C11 and errs if the return is not 7)
        var chain = new Fn((k, f, s) =>
        {
            if (k == "Check") { s.Static(K("C11"), "call"); if (f.Value(Ret("C11")) is var v && v.State != Val.S.Top && !v.Equals(Val.Of(7))) s.Static(K("Error"), "not 7"); }
            else if (k == "C0") s.Contribute(Ret("C0"), Val.Of(7));
            else if (k[0] == 'C') { int i = int.Parse(k[1..]); s.Static(K("C" + (i - 1)), "call"); s.Contribute(Ret(k), f.Value(Ret("C" + (i - 1)))); }
            return true;
        });
        var e3 = new Engine([chain], Checked);
        e3.Root(K("Check"), "entry");
        var r3 = e3.Run();
        c.True("751 a twelve-link chain of returns settles in one run", r3.IsMarked(K("C0")) && !r3.IsMarked(K("Error")));
        c.Eq("751 the last return is the first's constant", r3.Value(Ret("C11")).ToString(), "7");

        // (a slot used by Main; the type T constructed only by Late, which Main reaches through two calls)
        foreach (bool construct in new[] { true, false })
        {
            var slots = new Fn((k, f, s) =>
            {
                switch (k)
                {
                    case "Main": s.Static(K("slot S"), "callvirt"); s.Static(K("A"), "call"); break;
                    case "A": s.Static(K("Late"), "call"); break;
                    case "Late": if (construct) s.Static(K("new T"), "newobj"); break;
                    case "slot S": s.Conditional(K("new T"), K("T.S"), "implementation"); s.Conditional(K("new U"), K("U.S"), "implementation"); break;
                }
                return true;
            });
            var e4 = new Engine([slots], Checked);
            e4.Root(K("Main"), "entry");
            var r4 = e4.Run();
            if (construct) c.True("752 a slot's implementation on a type constructed later is marked", r4.IsMarked(K("T.S")) && !r4.IsMarked(K("U.S")));
            else c.True("752 no implementation on a type never constructed", !r4.IsMarked(K("T.S")));
        }

        // (a loop that widens its own range by one each time: without widening it would never end)
        var loop = new Fn((k, f, s) =>
        {
            if (k == "Loop")
            {
                var v = f.Value(Arg("i"));
                s.Contribute(Arg("i"), v.State == Val.S.Top ? Val.Of(0) : v.IsInt(out long lo, out long hi) ? Val.Between(lo, hi + 1) : Val.Bottom);
            }
            return true;
        });
        var e5 = new Engine([loop], Checked);
        e5.Root(K("Loop"), "entry");
        var r5 = e5.Run();
        c.True("753 a descending range is widened and the run ends", r5.Value(Arg("i")).State == Val.S.Bottom && e5.Processed < 20);

        // (a source that drops a dependency when its fact gets weaker)
        var bad = new Fn((k, f, s) =>
        {
            if (k == "Main") { s.Static(K("X"), "call"); s.Contribute(Arg("X"), Val.Of(1)); s.Static(K("Y"), "call"); }
            if (k == "Y") s.Contribute(Arg("X"), Val.Of(2));
            if (k == "X" && f.Value(Arg("X")).IsConst) s.Static(K("OnlyWhenConst"), "wrong way round");
            return true;
        });
        var e6 = new Engine([bad], new EngineOptions { Check = true });
        e6.Root(K("Main"), "entry");
        string? err = null;
        try { e6.Run(); } catch (DataflowCheckException x) { err = x.Message; }
        c.True("754 the check finds a source that is not monotone", err != null && err.Contains("OnlyWhenConst"));

        // (the same graph twice: the same text)
        string Graph()
        {
            var g = new Engine([chain, web], Checked);
            g.Root(K("Check"), "entry"); g.Root(K("Main"), "entry");
            var w = new StringWriter();
            g.Run().WriteGraph(w);
            return w.ToString();
        }
        c.Eq("755 the same graph gives the same nodes, ids and edges", Graph(), Graph());
    }
}
