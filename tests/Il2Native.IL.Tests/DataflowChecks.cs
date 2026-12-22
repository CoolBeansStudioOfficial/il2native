using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;

namespace Il2Native.IL.Tests;

/// <summary>The whole-program fixed point's engine (Reach/Dataflow/Engine.cs) on small graphs
/// made of text nodes, with no program: the shapes that the rounds could not handle and the engine's own guarantees.
/// <list type="bullet">
/// <item>a web entered only through a fact its own code produces is never marked;</item>
/// <item>a chain of twelve facts, one per callee, settles in one run (the rounds needed one round per link);</item>
/// <item>a conditional dependency (a slot used and a type constructed) is marked whichever comes first, and not at all
/// when the type is never constructed;</item>
/// <item>a fact that keeps descending is widened, so the run ends;</item>
/// <item>the check finds a source that is not monotone;</item>
/// <item>the same graph gives the same nodes, ids and edges twice; ReadOnlySpan&lt;char&gt;.ToString needs string.Ctor, code after an inline-expanded intrinsic stays executable, a call only the final body makes passes its arguments, and an instance method with no receiver is not imported (the IL CoreLib);</item>
/// <item>(core) a batch's reads are registered before its sink calls are replayed, and the order its sources run in does
/// not change the graph; a coarse read runs its reader again only when its answer changes; a resumed run equals a run with
/// every root from the start; each node's reads are recorded with their answers; a node no longer depended on is not live;
/// the check sees a narrowing type set, and accepts losing a call only when the node read the callee's known return, or a fact-guarded replacement after a changed read; every source that handles a node runs for it.</item>
/// </list></summary>
static class DataflowChecks
{
    /// <summary>A source from a function per node key.</summary>
    sealed class Fn(Func<string, IFactView, IDepSink, bool> f) : IDependencySource
    {
        public bool Handles(DepNode n) => n is KeyNode;
        public void Dependencies(DepNode n, IFactView facts, IDepSink sink) => f(((KeyNode)n).Key, facts, sink);
    }

    /// <summary>A source for the root node alone.</summary>
    sealed class Root(Action<DepNode, IDepSink> f) : IDependencySource
    {
        public bool Handles(DepNode n) => n is RootNode;
        public void Dependencies(DepNode n, IFactView facts, IDepSink sink) => f(n, sink);
    }

    static KeyNode K(string s) => new(s);
    static EngineOptions Checked => new() { Check = true, CheckLog = false };
    static Cell Arg(string m, int i = 0) => new('a', m, i);
    static Cell Ret(string m) => new('r', m);

    public static void Run(Checks c)
    {
        c.Section("dataflow engine");

        // Diagnostic names are not dataflow inputs: changing a label cannot turn
        // a callback-like obligation into a managed call or vice versa.
        var roles = new Engine([new Root((_, s) =>
        {
            s.Static(K("external"), "call");
            s.ManagedDependency(K("managed"), "unrelated diagnostic label");
            s.ManagedDependency(K("replacement"), "another label", replacement: true);
        })], Checked);
        roles.Root(new RootNode("roles"), "test");
        var roleEdges = roles.Run().LiveEdgesWithOrigins.ToDictionary(e => e.To, e => e.Origin);
        c.True("scan handoff carries managed flow and external obligations independently of diagnostic labels",
            roleEdges[K("external")] == DependencyOrigin.ExternalObligation &&
            roleEdges[K("managed")] == DependencyOrigin.ManagedFlow &&
            roleEdges[K("replacement")] == DependencyOrigin.ManagedFlow);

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
        var e6 = new Engine([bad], new EngineOptions { Check = true, CheckLog = false });
        e6.Root(K("Main"), "entry");
        string? err = null;
        try { e6.Run(); } catch (DataflowCheckException x) { err = x.Message; }
        c.True("754 the check finds a source that is not monotone", err != null && err.Contains("OnlyWhenConst"));

        // (755: newobj string over a span: the import's newobj names string's .ctor, lowering calls string.Ctor (the
        // constructor target); the final body's executable calls count it, so ReadOnlySpan<char>.ToString needs it. On the
        // IL CoreLib, with the check.)
        if (EndToEnd.FrameworkDir() is { } fw)
        {
            // (a program's engine run on the IL CoreLib, with the check counting)
            // (in the order every queued node runs in each batch: 759's rise needs the format lowering to see the boxed int first)
            Result OnFramework(string name, string source)
            {
                var refs = System.IO.Directory.GetFiles(fw, "*.dll");
                var dll = Build.Compile(name, [source], refs.Where(r => !System.IO.Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(System.IO.Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray());
                var ctx = new Il2Native.IL.Types.IlContext(TestConfiguration.Browser32);
                ctx.AddAssemblies(refs.Append(dll));
                ctx.SetCoreLib();
                return new Il2Native.IL.Lower.IlCompiler(ctx, TestConfiguration.BuildTarget()).DataflowRun(ctx.Load(name).EntryPoint!, new EngineOptions { Check = true, CheckLog = true, CheckPrint = false, FreshFirst = false });
            }
            MethodNode? Live(Result r, string type, string name) => r.LiveNodes.OfType<MethodNode>().FirstOrDefault(n => n.Method.GetName() == name && n.Method.OwningType.ToString()!.Contains(type));
            var r755 = OnFramework("df755", "class P { static int Main() { System.ReadOnlySpan<char> s = \"ab\"; return s.ToString().Length; } }");
            var toString = Live(r755, "ReadOnlySpan", "ToString");
            var reachInputs = new ScanReachInputs(r755);
            c.True("solve inputs preserve the scan's callable methods, constructions and external entry",
                reachInputs.Methods.SequenceEqual(r755.LiveNodes.OfType<MethodNode>().Select(n => n.Method)) &&
                reachInputs.Constructed.SequenceEqual(r755.LiveNodes.OfType<ConstructedNode>().Select(n => n.Type)) &&
                reachInputs.IsExternal(reachInputs.Methods.Single(m => m.GetName() == "Main" && m.OwningType.ToString()!.Contains("df755"))));
            var ctor = r755.LiveNodes.OfType<MethodNode>().FirstOrDefault(n => n.Method.GetName() == "Ctor" && n.Method.OwningType.IsString && n.Method.Signature.Length == 1 && n.Method.Signature[0].ToString()!.Contains("ReadOnlySpan"));
            var gw = new System.IO.StringWriter();
            r755.WriteGraph(gw);
            bool edge = toString != null && ctor != null && gw.ToString().Split('\n').Any(l => l.StartsWith($"E\t{r755.IdOf(toString)}\t{r755.IdOf(ctor)}\t"));
            c.True("755 ReadOnlySpan<char>.ToString needs string.Ctor (newobj string: the constructor target), and is monotone",
                edge && !r755.NotMonotone.Any(v => v.Contains("ReadOnlySpan`1<char>.ToString")));
            // (a call's arguments come from the body the call is in, the final one: string.Format over string arguments is
            // lowered to string.Concat8 only by the import with facts (the idioms' format lowering), so Concat8 is called by the
            // final body alone; its first argument is the literal piece "[", not the Bottom the first body's arguments gave)
            var r755c = OnFramework("df755c", "class P { static int Main(string[] a) { return string.Format(\"[{0}]\", a.Length > 0 ? a[0] : \"x\").Length; } }");
            var concat = Live(r755c, "String", "Concat8") ?? r755c.LiveNodes.OfType<MethodNode>().FirstOrDefault(n => n.Method.GetName() == "Concat8");
            c.True("755 a call only the final body makes passes the final body's arguments",
                concat != null && r755c.Value(new Cell('a', concat.Method, 0)).State != Val.S.Bottom && !r755c.NotMonotone.Any(v => v.Contains("df755c")));
            // (a call the facts introduced is a replacement: Use's argument is exactly a D1 when Use is first imported, so its
            // final body calls D1.M directly; Later, reached a few calls further on, passes a D2, and Use's call becomes a
            // dispatch. The direct call is lost under weaker facts, which the check accepts for a call only the final body made.
            // Exact argument types are values' facts: on core alone the argument is NonNull and the call never devirtualizes.)
            var r755f = OnFramework("df755f", "abstract class B { public abstract int M(); } class D1 : B { public override int M() => 1; } class D2 : B { public override int M() => 2; } class P { static int Use(B b) => b.M(); static int Later() => Use(new D2()); static int C1() => C2(); static int C2() => C3(); static int C3() => Later(); static int Main() { return Use(new D1()) + C1(); } }");
            c.True("755 a devirtualized call lost when the receiver's types grow is an allowed loss (a call the facts introduced)",
                Live(r755f, "D2", "M") != null && !r755f.NotMonotone.Any(v => v.Contains("df755f")));
            // (no receiver, no body: an instance method of a class never constructed, called on a field that holds null, gets Null
            // for `this` (callvirt: .NET throws in the caller; C# emits no `call` there) and is imported, so Side is reached; f07's
            // ManualResetEventSlim.Set(bool), whose receiver no way in passes (no ManualResetEventSlim is made), is marked, not
            // imported (Result.NoReceiver), and the Lock code behind it is not marked)
            var r755d = OnFramework("df755d", "class C { public void M() { P.Side(); } } class P { public static int s; static C? f; public static void Side() { s++; } static int Main() { try { f!.M(); } catch (System.NullReferenceException) { return 1; } return 0; } }");
            var cm = Live(r755d, "C", "M");
            c.True("755 an instance method called on null is imported (its `this` is Null, not Top)", cm != null && !r755d.NoReceiver(cm.Method) && Live(r755d, "P", "Side") != null);
            var f07Rel = System.IO.Path.Combine("tests", "Il2Native.IL.Tests", "FrameworkPrograms", "f07_boxed_structs.cs");
            var f07 = System.IO.File.ReadAllText(System.IO.File.Exists(f07Rel) ? f07Rel : System.IO.Path.Combine(EndToEnd.RepoRoot, f07Rel));
            // (with the console text rule off: the stock console's writer is what marks ManualResetEventSlim.Set, the method looked at)
            var textOff = Il2Native.IL.Lower.ConsoleIdiom.TextOff;
            Il2Native.IL.Lower.ConsoleIdiom.TextOff = true;
            Result r755e;
            try { r755e = OnFramework("df755e", f07); }
            finally { Il2Native.IL.Lower.ConsoleIdiom.TextOff = textOff; }
            // (759: a value rise downstream of a lost replacement. f750's format hole holds a boxed int at first, so the format
            // lowering takes string.Format to Concat8, whose "" reaches the Concat after it; once a Point is stored the lowering
            // is given up and Format, its return still Top, comes back. The check accepts the rise and counts it: no node not
            // monotone. The program's output against .NET is f750 in the end-to-end group.)
            var f750Rel = System.IO.Path.Combine("tests", "Il2Native.IL.Tests", "FrameworkPrograms", "f750_format_hole_falls.cs");
            var r759v = OnFramework("df759v", System.IO.File.ReadAllText(System.IO.File.Exists(f750Rel) ? f750Rel : System.IO.Path.Combine(EndToEnd.RepoRoot, f750Rel)));
            var represented = r759v.NodesOf<MethodNode>().First(n => n.Method.GetName() == "Main").Method.OwningType;
            var runtimeType = represented.Context.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: true);
            var typeObject = Val.TypeObject(represented);
            c.True("759 a known Type object weakens to its RuntimeType without losing the class",
                Equals(typeObject.Obj, represented) && Val.Meet(typeObject, Val.Exact(runtimeType)).Equals(Val.Exact(runtimeType)));
            c.True("759 a value rise downstream of a lost replacement is accepted and counted, not a node not monotone",
                r759v.ValueRises > 0 && r759v.NotMonotone.Count == 0);
            var set = r755e.NodesOf<MethodNode>().FirstOrDefault(n => n.Method.GetName() == "Set" && n.Method.OwningType.ToString()!.Contains("ManualResetEventSlim") && n.Method.Signature.Length == 1);
            c.True("755 a marked instance method no way in passes a receiver to is not imported, and what it would call is not marked",
                set != null && r755e.NoReceiver(set.Method) && !r755e.NodesOf<MethodNode>().Any(n => n.Method.GetName() == "TryEnterSlow"));
            // (an intrinsic expanded where it is called (RuntimeType.CreateInstanceMono) has a return fact of Bottom, so the
            // code after a call to it is not waiting on a Top return: RuntimeType.CreateInstanceDefaultCtor, rooted alone,
            // returns what CreateInstanceMono gives, Bottom; without it, Top, and its callers' code after the call never runs)
            {
                var refs = System.IO.Directory.GetFiles(fw, "*.dll");
                var ctx = new Il2Native.IL.Types.IlContext(TestConfiguration.Browser32);
                ctx.AddAssemblies(refs);
                ctx.SetCoreLib();
                var rt = (Internal.TypeSystem.MetadataType)ctx.SystemModule.GetType("System"u8, "RuntimeType"u8);
                var dc = rt.GetMethods().First(m => m.GetName() == "CreateInstanceDefaultCtor");
                // (the receiver exists: a RuntimeType constructed from the roots, by a second source)
                var made = new Root((n, sink) => { if (n is RootNode) sink.Static(new ConstructedNode(rt), "a Type object"); });
                var r755b = new Il2Native.IL.Lower.IlCompiler(ctx, TestConfiguration.BuildTarget()).DataflowRun(dc, new EngineOptions { Check = true, CheckLog = true, CheckPrint = false }, [made]);
                c.Eq("755 the return after a call to an intrinsic expanded where it is called is not Top", r755b.Value(new Cell('r', dc)).ToString(), "Bottom");
            }
        }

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

        // (756: the batch order. A node's sink calls are replayed after every batch node's reads are registered: Writer
        // and Reader are in one batch, Reader read the cell before Writer's contribution was applied, so it runs again. And
        // the order the batch's sources run in (an executor's) does not change the graph.)
        var batch = new Fn((k, f, s) =>
        {
            switch (k)
            {
                case "Main": s.Static(K("Writer"), "call"); s.Static(K("Reader"), "call"); break;
                case "Writer": s.Contribute(Arg("v"), Val.Of(5)); break;
                case "Reader": if (f.Value(Arg("v")) is { State: not Val.S.Top } rv) s.Static(K("Saw " + rv), "read"); break;
            }
            return true;
        });
        string BatchGraph(bool reverse, IDependencySource src, params string[] roots)
        {
            var g = new Engine([src], new EngineOptions { Check = true, CheckLog = false, ReverseOrder = reverse });
            foreach (var r in roots) g.Root(K(r), "entry");
            var res = g.Run();
            var w = new StringWriter();
            res.WriteGraph(w);
            return w.ToString();
        }
        var eb = new Engine([batch], Checked);
        eb.Root(K("Main"), "entry");
        var rb = eb.Run();
        c.True("756 a node that read a cell another node of its batch changes runs again", rb.IsMarked(K("Saw 5")) && eb.Redone >= 1);
        c.Eq("756 the order a batch's sources run in does not change the graph (the web, the chain, the batch)",
            BatchGraph(true, chain, "Check") + BatchGraph(true, web, "Main") + BatchGraph(true, batch, "Main"),
            BatchGraph(false, chain, "Check") + BatchGraph(false, web, "Main") + BatchGraph(false, batch, "Main"));

        // (757: coarse reads. Cutter asks whether exactly one type is constructed under Base; the set grows from none to one
        // (the answer changes: it runs again) to two (it changes again) to three (the same answer, "many": it is not run again))
        int cutterRuns = 0;
        var baseCell = new Cell('c', "Base");
        var coarse = new Fn((k, f, s) =>
        {
            switch (k)
            {
                case "Main": s.Static(K("Cutter"), "call"); s.Static(K("A"), "call"); break;
                case "A": s.Add(baseCell, "T1"); s.Static(K("B"), "call"); break;
                case "B": s.Add(baseCell, "T2"); s.Static(K("C"), "call"); break;
                case "C": s.Add(baseCell, "T3"); break;
                case "Cutter":
                    cutterRuns++;
                    var one = f.Ask(baseCell, Coarse.Single);
                    if (one.Count == 1) s.Static(K("Exact " + one.One), "one type");
                    if (one.Count == 2) s.Static(K("Dispatch"), "many types");
                    break;
            }
            return true;
        });
        var ec = new Engine([coarse], new EngineOptions { Check = false, FreshFirst = false });
        ec.Root(K("Main"), "entry");
        var rc = ec.Run();
        c.True("757 a coarse read runs its reader again when its answer changes (none, one, many)", rc.IsMarked(K("Exact T1")) && rc.IsMarked(K("Dispatch")));
        c.Eq("757 and not when the set grows with the same answer (a third type: still many)", cutterRuns + " runs, " + ec.Cutoffs + " cut off", "3 runs, 1 cut off");
        c.Eq("757 the read's answer is recorded as its text", string.Join(" | ", rc.Reads(K("Cutter")).Select(r => r.ToString())), "c Base = many");

        // (758: resume. Run to the fixed point, then a new root whose contribution weakens a fact an earlier node read: that
        // node runs again, and the result is the one a run with both roots from the start gives)
        IEnumerable<string> Facts(Result r) => r.Nodes.Select(n => n.ToString()!).OrderBy(x => x, StringComparer.Ordinal).Append("v=" + r.Value(Arg("Write")));
        var e7 = new Engine([web], Checked);
        e7.Root(K("Main"), "entry");
        var r7 = e7.Run();
        bool before = !r7.IsMarked(K("Throw"));
        var late = new Fn((k, f, s) =>
        {
            if (k == "Late caller") { s.Static(K("Write"), "call"); s.Contribute(Arg("Write"), Val.Of(-1)); }
            else web.Dependencies(K(k), f, s);
            return true;
        });
        (Engine, Result) Both(bool resume)
        {
            var g = new Engine([late], Checked);
            g.Root(K("Main"), "entry");
            if (resume) g.Run();
            g.Root(K("Late caller"), "a caller found later");
            return (g, g.Run());
        }
        var (resumedEngine, resumed) = Both(true);
        var (_, fresh) = Both(false);
        c.True("758 a resumed run reaches what the new root makes reachable", before && resumed.IsMarked(K("Throw")) && resumedEngine.Resumes == 1);
        c.Eq("758 a resumed run gives the same nodes and facts as one with every root from the start", string.Join(",", Facts(resumed)), string.Join(",", Facts(fresh)));

        var members = new Cell('i', "closed inventory");
        var propagation = new Fn((k, f, s) =>
        {
            if (k == "Seed" || k == "Extension")
            {
                s.Add(members, k);
                s.Contribute(Arg("closed value"), Val.Of(k == "Seed" ? 1 : 2));
                s.Static(K("Reader"), "observe");
            }
            if (k == "Reader") { f.Set(members); f.Value(Arg("closed value")); }
            return true;
        });
        var continuing = new Engine([propagation], Checked);
        continuing.Root(K("Seed"), "entry");
        var published = continuing.Run();
        var publishedSet = published.Set(members);
        var beforeGraph = new StringWriter();
        published.WriteGraph(beforeGraph);
        continuing.Root(K("Extension"), "another root");
        c.True("758 adding a root does not mutate a published result's identities", !published.IsMarked(K("Extension")));
        var next = continuing.Run();
        var afterGraph = new StringWriter();
        published.WriteGraph(afterGraph);
        c.True("758 old and new publications have independent facts and graph edges",
            beforeGraph.ToString() == afterGraph.ToString() &&
            publishedSet.SequenceEqual(["Seed"]) && published.Set(members).SequenceEqual(["Seed"]) &&
            published.Value(Arg("closed value")).Equals(Val.Of(1)) &&
            published.Reads(K("Reader")).Single(x => x.Cell == Arg("closed value")).Answer == "1" &&
            next.Set(members).SequenceEqual(["Seed", "Extension"]) &&
            next.IsLive(K("Extension")) && !next.Value(Arg("closed value")).Equals(Val.Of(1)));

        // (759: what an import read, in order, with its answers (the import cache's key); a node no longer depended on is not
        // live; the check sees a type set that narrows)
        var reads = new Fn((k, f, s) =>
        {
            switch (k)
            {
                case "Main": s.Static(K("R"), "call"); s.Contribute(Arg("R"), Val.Of(3)); s.Static(K("Folder"), "call"); break;
                case "R": f.Value(Arg("R")); f.IsMarked(K("Main")); f.Types(new Cell('t', "R")); f.Set(new Cell('i', "S")); break;
                // (calls Callee while its return is not known, then uses the return and drops the call)
                case "Folder": if (f.Value(Ret("Callee")).State == Val.S.Top) s.Static(K("Callee"), "call"); break;
                case "Callee": s.Contribute(Ret("Callee"), Val.Of(1)); break;
            }
            return true;
        });
        // (the check accepts the fold: Folder read Callee's return and it is no longer Top)
        var e8 = new Engine([reads], Checked);
        e8.Root(K("Main"), "entry");
        var r8 = e8.Run();
        c.Eq("759 the reads of a node in order, with their answers", string.Join(" | ", r8.Reads(K("R")).Select(r => r.ToString())), "a R = 3 | m Main = 1 | t R = Top | i S = ");
        c.True("759 a node marked earlier and no longer depended on is not live (its contributions stay)", r8.IsMarked(K("Callee")) && !r8.IsLive(K("Callee")) && r8.IsLive(K("R")) && r8.Value(Ret("Callee")).ToString() == "1");
        // (the same loss without the read of the callee's return stays an error: Dropper drops Callee when Callee's
        // argument is known)
        var dropper = new Fn((k, f, s) =>
        {
            switch (k)
            {
                case "Main": s.Static(K("Dropper"), "call"); s.Static(K("Setter"), "call"); break;
                case "Setter": s.Contribute(Arg("Callee"), Val.Of(1)); break;
                case "Dropper": if (f.Value(Arg("Callee")).State == Val.S.Top) s.Static(K("Callee"), "call"); break;
            }
            return true;
        });
        var e10 = new Engine([dropper], Checked);
        e10.Root(K("Main"), "entry");
        string? err10 = null;
        try { e10.Run(); } catch (DataflowCheckException x) { err10 = x.Message; }
        c.True("759 the check accepts a call folded on its callee's known return, and no other loss of a call", err10 != null && err10.Contains("Dropper") && r8.IsMarked(K("Callee")));
        // (a fact-guarded replacement: Guarded calls the helper H while g is Top, the call C once g falls; the check accepts
        // losing H, declared as a replacement, since a cell Guarded read changed. And every source that handles a node runs
        // for it, in one processing: Extra adds to Guarded's.)
        var guarded = new Fn((k, f, s) =>
        {
            switch (k)
            {
                case "Main": s.Static(K("Guarded"), "call"); s.Static(K("Weakener"), "call"); break;
                case "Weakener": s.Contribute(Arg("g"), Val.Bottom); break;
                case "Guarded":
                    if (f.Value(Arg("g")).State == Val.S.Top) s.Replacement(K("H"), "idiom");
                    else s.Static(K("C"), "call");
                    break;
            }
            return true;
        });
        var extra = new Fn((k, f, s) => { if (k == "Guarded") s.Static(K("FromExtra"), "facet"); return true; });
        var e11 = new Engine([guarded, extra], Checked);
        e11.Root(K("Main"), "entry");
        var r11 = e11.Run();
        c.True("759 the check accepts losing a fact-guarded replacement once a cell the node read changed", r11.IsMarked(K("H")) && !r11.IsLive(K("H")) && r11.IsLive(K("C")) && e11.Violations == 0);
        c.True("759 every source that handles a node runs for it", r11.IsLive(K("FromExtra")));
        // (the same with two questions of one cell: only the second answer changes, and that is a changed read: the reads of
        // a cell are compared in order, not the first alone.)
        var asked = new Cell('c', "S");
        var twice = new Fn((k, f, s) =>
        {
            switch (k)
            {
                case "Main": s.Add(asked, "A"); s.Static(K("Guarded"), "call"); s.Static(K("Adder"), "call"); break;
                case "Adder": s.Add(asked, "B"); break;
                case "Guarded":
                    bool hasA = f.Ask(asked, x => Coarse.Contains(x, "A"));
                    bool hasB = f.Ask(asked, x => Coarse.Contains(x, "B"));
                    if (hasA && !hasB) s.Replacement(K("H"), "idiom");
                    else s.Static(K("C"), "call");
                    break;
            }
            return true;
        });
        var e12 = new Engine([twice], Checked);
        e12.Root(K("Main"), "entry");
        string? err12 = null;
        Result? r12 = null;
        try { r12 = e12.Run(); } catch (DataflowCheckException x) { err12 = x.Message; }
        c.True("759 a changed answer to a second question of one cell is a changed read", err12 == null && r12 != null && r12.IsMarked(K("H")) && !r12.IsLive(K("H")) && r12.IsLive(K("C")));
        // (one of two calls folded on the callee's known return: the meet of the calls left can be narrower, and the check
        // accepts it, as it accepts losing the call (ruling C); a contribution that narrows with no such read it does not.)
        var twoSites = new Fn((k, f, s) =>
        {
            switch (k)
            {
                case "Main": s.Static(K("Two"), "call"); break;
                case "Two":
                    s.Static(K("F"), "call");
                    if (f.Value(Ret("F")).State == Val.S.Top) s.Contribute(Arg("F"), Val.Of(1));
                    s.Contribute(Arg("F"), Val.Of(2));
                    break;
                case "F": s.Contribute(Ret("F"), Val.Of(7)); break;
            }
            return true;
        });
        var e13 = new Engine([twoSites], Checked);
        e13.Root(K("Main"), "entry");
        string? err13 = null;
        try { e13.Run(); } catch (DataflowCheckException x) { err13 = x.Message; }
        c.True("759 the check accepts a callee's argument meet that narrows when one of its calls folded", err13 == null);
        var narrow = new Fn((k, f, s) =>
        {
            if (k == "Main") { s.Static(K("N"), "call"); s.Static(K("M"), "call"); }
            if (k == "M") s.Contribute(Arg("x"), Val.Bottom);
            if (k == "N") s.ContributeTypes(new Cell('t', "N"), f.Value(Arg("x")).State == Val.S.Top ? TypeSet.Bottom : TypeSet.Top);
            return true;
        });
        var e9 = new Engine([narrow], Checked);
        e9.Root(K("Main"), "entry");
        string? err9 = null;
        try { e9.Run(); } catch (DataflowCheckException x) { err9 = x.Message; }
        c.True("759 the check sees a type-set contribution that narrows", err9 != null && err9.Contains("t N"));
    }
}
