using Il2Native.IL.Lower;
using Il2Native.IL.Memory;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

/// <summary>Memory/GroupSplit.cs: the split check's answer and report on a compiler-shaped program
/// whose type-system side and work side are split, and on the same program with one edge from the type system back to the
/// work (a typed field, then an object field), which joins them. The programs are reached and solved twice by the real reach
/// phase, as GroupChecks does (the second solve is the first with type sets, which the groups are built from).</summary>
static class SplitChecks
{
    // (a type system: modules, types and methods that refer to each other in both directions, held by a context; work: nodes and
    // bodies that refer to each other and into the type system, owned by a compiler. EDGE is where a variant adds an edge back.)
    const string Source = """
        using System;
        public delegate void Done();
        namespace TS
        {
            public class Context { public Module[] Modules = new Module[2]; public TypeRec Object; public object Tag; /*EDGE-FIELD*/ }
            public class Module { public TypeRec[] Types = new TypeRec[4]; public Context Ctx; public string Name; }
            public class TypeRec { public Module Module; public MethodRec[] Methods = new MethodRec[2]; public TypeRec Base; }
            public class MethodRec { public TypeRec Owner; public string Name; }
        }
        namespace W
        {
            public class Node { public Node Next; public Body Body; public TS.MethodRec Method; public TS.TypeRec Type; public object X; }
            public class Body { public Node[] Nodes = new Node[8]; public TS.MethodRec Method; public Compiler Owner; }
            public class Compiler { public TS.Context Ctx; public Body Current; public Body[] Done = new Body[4]; public void Finish() { Current = null; } }
        }
        public static class P
        {
            static void TieModule(TS.Context c, TS.Module m, int i) { m.Ctx = c; c.Modules[i] = m; }
            static void TieType(TS.TypeRec t, TS.Module m, int i) { t.Module = m; m.Types[i] = t; }
            static void TieMethod(TS.MethodRec r, TS.TypeRec t, int i) { r.Owner = t; t.Methods[i] = r; }
            static void Derive(TS.TypeRec t, TS.TypeRec b) { t.Base = b; }
            static void Tag(TS.Context c, object o) { c.Tag = o; }
            static void Put(W.Body b, W.Node n, int i) { n.Body = b; b.Nodes[i] = n; }
            static void Chain(W.Node a, W.Node b) { a.Next = b; b.Next = a; }
            static void Own(W.Compiler c, W.Body b, int i) { b.Owner = c; c.Current = b; c.Done[i] = b; }
            static void Use(W.Node n, TS.MethodRec m, TS.TypeRec t, object x) { n.Method = m; n.Type = t; n.X = x; }
            static void Open(W.Compiler w, TS.Context c) { w.Ctx = c; /*EDGE-STORE*/ }
            public static void Main()
            {
                var ctx = new TS.Context();
                var mod = new TS.Module { Name = "m" };
                TieModule(ctx, mod, 0);
                var obj = new TS.TypeRec(); TieType(obj, mod, 0); ctx.Object = obj;
                var t = new TS.TypeRec(); TieType(t, mod, 1); Derive(t, obj);
                var run = new TS.MethodRec { Name = "Run" }; TieMethod(run, t, 0);
                Tag(ctx, mod); Tag(ctx, "context");
                var comp = new W.Compiler();
                Open(comp, ctx);
                for (int phase = 0; phase < 3; phase++)
                {
                    var body = new W.Body { Method = run };
                    Own(comp, body, phase);
                    var a = new W.Node(); var b = new W.Node();
                    Put(body, a, 0); Put(body, b, 1); Chain(a, b);
                    Use(a, run, t, run); Use(b, run, obj, "s"); Use(b, run, obj, t);
                    comp.Current = null;
                }
                Console.WriteLine(ctx.Modules[0].Types[1].Methods[0].Name);
            }
        }
        """;

    const string Sides = "]TS.;]W.";

    public static void Run(Checks c)
    {
        c.Section("split: the split check on a compiler-shaped program");
        if (Groups.Off) { c.Info("IL2NATIVE_NO_GROUPS=1: skipped"); return; }

        // (side names)
        c.True("a side name matches its type and the type's instantiations and nested types", GroupSplit.NameMatches("T [a]P.Node", "]P.Node") && GroupSplit.NameMatches("T [a]P.Node`1<int>", "]P.Node") && GroupSplit.NameMatches("T [a]P.Node+Kind", "]P.Node"));
        c.True("a side name does not match a longer name", !GroupSplit.NameMatches("T [a]P.NodeList", "]P.Node"));
        c.True("a side name ending in '.' takes the namespace", GroupSplit.NameMatches("T [a]P.Q.Node", "]P.") && !GroupSplit.NameMatches("T [a]PQ.Node", "]P."));

        // (split: no field of the type system can hold a work object; the object Tag holds only a module and a string)
        var (sol, g, mod) = Solve("split0", Source);
        if (g == null) { c.True("the groups were computed on the second solve (type sets solved)", false); return; }
        TypeDesc T(Internal.TypeSystem.Ecma.EcmaModule m, string ns, string name) => m.GetType(System.Text.Encoding.UTF8.GetBytes(ns), System.Text.Encoding.UTF8.GetBytes(name));
        var m0 = mod;
        int sccModule = g.SccOf(T(m0, "TS", "Module")), sccNode = g.SccOf(T(m0, "W", "Node")), sccBody = g.SccOf(T(m0, "W", "Body"));
        c.True($"both sides have cycles of their own (TS.Module in group {sccModule}, W.Node in {sccNode}, W.Body in {sccBody})", sccModule > 0 && sccNode > 0 && sccBody > 0);
        var r = GroupSplit.Analyze(sol!, g, Sides);
        c.Info(r.Text.TrimEnd().Replace("\n", "\n   "));
        c.True("split: the check says ok", r.Split && r.Text.StartsWith("groups-split: ok"));
        c.True($"split: both sides are found (A {r.SideA} types, B {r.SideB})", r.SideA >= 4 && r.SideB >= 3);
        c.Eq("split: no shared component", r.Shared.Count, 0);
        c.Eq("split: no key joins the sides", r.JoinKeys.Count, 0);
        c.True("split: the work's stores into the type system leave its component (W.Node in another group than TS.Module)", sccNode != sccModule);
        var again = GroupSplit.Analyze(sol!, g, Sides);
        c.Eq("split: the report is the same when asked again", again.Text, r.Text);
        c.True("split: the sides swapped give the same answer", GroupSplit.Analyze(sol!, g, "]W.;]TS.").Split);
        c.True("a malformed sides switch is reported, not taken as split", GroupSplit.Analyze(sol!, g, "]TS.") is { Split: false } bad && bad.Text.Contains("two sides"));
        c.True("a side that matches nothing is noted", GroupSplit.Analyze(sol!, g, "]TS.;]Nowhere.").Text.Contains("matches no constructed type"));

        // (unsplit by a typed field: the context keeps the compiler)
        var typed = Source.Replace("/*EDGE-FIELD*/", "public W.Compiler Last;").Replace("/*EDGE-STORE*/", "c.Last = w;");
        var (sol1, g1, mod1) = Solve("split1", typed);
        if (g1 == null) { c.True("unsplit (typed): the groups were computed", false); return; }
        var m1 = mod1;
        var r1 = GroupSplit.Analyze(sol1!, g1, Sides);
        c.Info(r1.Text.TrimEnd().Replace("\n", "\n   "));
        c.True("unsplit (typed): the check fails", !r1.Split && r1.Text.StartsWith("groups-split: FAIL"));
        c.True("unsplit (typed): the shared group is the one TS.Context and W.Compiler are in", r1.Shared.Count == 1 && g1.SccOf(T(m1, "TS", "Context")) == r1.Shared[0] && g1.SccOf(T(m1, "W", "Compiler")) == r1.Shared[0]);
        c.True("unsplit (typed): the chain from A to B names the field that holds the compiler (TS.Context::Last)", r1.JoinKeys.Any(k => k.Contains("TS.Context::Last")) && r1.Text.Contains("A -> B"));
        c.True("unsplit (typed): the chain back names a work field into the type system", r1.Text.Contains("B -> A") && r1.JoinKeys.Any(k => k.Contains("W.")));
        c.True("unsplit (typed): the key's set is exact (an edge of the program, not of imprecision)", r1.Text.Contains("TS.Context::Last: exact"));

        // (unsplit by an object field: the context's Tag is also given a body)
        var tagged = Source.Replace("/*EDGE-STORE*/", "Tag(c, w.Current);");
        var (sol2, g2, _) = Solve("split2", tagged);
        if (g2 == null) { c.True("unsplit (object): the groups were computed", false); return; }
        var r2 = GroupSplit.Analyze(sol2!, g2, Sides);
        c.Info(r2.Text.TrimEnd().Replace("\n", "\n   "));
        c.True("unsplit (object): the check fails", !r2.Split);
        c.True("unsplit (object): the chain from A to B goes through the object field TS.Context::Tag", r2.JoinKeys.Any(k => k.Contains("TS.Context::Tag")));

        // (unsplit by a delegate: the context keeps a callback bound to the compiler; on the framework, whose delegates have their
        // target slot, which the stub CoreLib's do not)
        var callback = Source.Replace("/*EDGE-FIELD*/", "public Done OnDone;").Replace("/*EDGE-STORE*/", "c.OnDone = w.Finish;");
        if (EndToEnd.FrameworkDir() is not { } fw0) { c.Info("no framework: the delegate variant is skipped"); Framework(c); return; }
        var (sol3, g3) = SolveOnFramework(fw0, "split3", callback);
        if (g3 == null) { c.True("unsplit (delegate): the groups were computed", false); return; }
        var r3 = GroupSplit.Analyze(sol3!, g3, Sides);
        c.Info(r3.Text.TrimEnd().Replace("\n", "\n   "));
        c.True("unsplit (delegate): the check fails", !r3.Split);
        c.True("unsplit (delegate): the shared component's delegate types are named", r3.Text.Contains("delegate types: ") && r3.Text.Contains("]Done"));
        c.True("unsplit (delegate): the chain from A to B goes through the delegate field and the delegate's target", r3.JoinKeys.Any(k => k.Contains("TS.Context::OnDone")) && r3.JoinKeys.Any(k => k.StartsWith("delegate target of ") || k.Contains("_target")));

        Framework(c);
    }

    /// <summary>The compiler-shaped programs of FrameworkPrograms (f740-f744; EndToEnd runs them against .NET): each names its sides in a
    /// "// split: A names;B names" line, and is reached and solved on the framework (the IL CoreLib and the stock libraries, whose
    /// collections, reflection and exceptions it uses) as the compiler's rounds do; the two sides must share no cycle-capable component.</summary>
    static void Framework(Checks c)
    {
        var fw = EndToEnd.FrameworkDir();
        if (fw == null) { c.Info("no framework (node tools/build-corelib.mjs, or IL2NATIVE_FRAMEWORK): the framework programs are skipped"); return; }
        foreach (var file in Directory.GetFiles(Build.Here("FrameworkPrograms"), "*.cs").OrderBy(f => f, StringComparer.Ordinal))
        {
            var src = File.ReadAllText(file);
            if (src.Split('\n').FirstOrDefault(l => l.StartsWith("// split: ", StringComparison.Ordinal)) is not { } line) continue;
            var name = Path.GetFileNameWithoutExtension(file);
            var sides = line["// split: ".Length..].Trim();
            // (its own assembly name: EndToEnd compiles the same program under its file name in this process and directory)
            var (sol, g) = SolveOnFramework(fw, name + "_split", src);
            if (g == null) { c.True($"{name}: the groups were computed", false); continue; }
            var r = GroupSplit.Analyze(sol!, g, sides);
            c.Info($"{name}: " + r.Text.TrimEnd().Replace("\n", "\n   "));
            if (src.Contains(".SetValue(", StringComparison.Ordinal)) c.True($"{name}: a reflection setter is reached (FieldInfo.SetValue)", sol!.ReflectionSetsFields);
            c.True($"{name}: both sides are found (A {r.SideA} types, B {r.SideB})", r.SideA > 0 && r.SideB > 0);
            c.True($"{name}: the type-system side and the work side share no cycle-capable component", r.Split);
        }
    }

    /// <summary>A program reached and solved twice on the framework (the IL CoreLib and the stock libraries).</summary>
    static (ProgramSolution? Sol, GroupFacts? G) SolveOnFramework(string fw, string name, string src)
    {
        var refs = Directory.GetFiles(fw, "*.dll");
        var dll = Build.Compile(name, [src], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray());
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var mod = ctx.Load(name);
        var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget());
        if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
        return SolveTwice(comp, mod);
    }

    static (ProgramSolution? Sol, GroupFacts? G) SolveTwice(IlCompiler comp, Internal.TypeSystem.Ecma.EcmaModule mod)
    {
        ProgramSolution? sol = null;
        for (int round = 0; round < 2; round++)
        {
            var solver = new Solver(comp);
            solver.Root(mod.EntryPoint!);
            solver.Reach();
            sol = solver.Solve();
        }
        return (sol, sol == null ? null : Groups.Of(sol));
    }

    static (ProgramSolution? Sol, GroupFacts? G, Internal.TypeSystem.Ecma.EcmaModule Mod) Solve(string name, string source)
    {
        var lib = Build.CoreLib();
        var prog = Build.Program(name, source);
        var ctx = new IlContext(TestConfiguration.Browser32);
        ctx.AddAssemblies([lib, prog]);
        ctx.SetCoreLib();
        var mod = ctx.Load(name);
        var (sol, g) = SolveTwice(new IlCompiler(ctx, TestConfiguration.BuildTarget()), mod);
        return (sol, g, mod);
    }
}
