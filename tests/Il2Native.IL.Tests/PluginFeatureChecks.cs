using System.Diagnostics;
using System.Text;
using Il2Native.IL.Ir;
using Il2Native.IL.Lower;
using Il2Native.IL.Plugins;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

using PluginContext = Il2Native.IL.Plugins.PluginContext;
using IPlugin = Il2Native.IL.Plugins.IPlugin;
using AccessKind = Il2Native.IL.Plugins.AccessKind;

/// <summary>The plugin interface's other parts, each against a small program: instrumenting before an
/// operation and after a write, a clone with an import suppressed, an export of an existing method, a custom section, a
/// diagnostic at a source position, the call graph (a virtual call's targets), loop rules, def-use, the CFG, and a
/// plugin of another interface version refused.</summary>
static class PluginFeatureChecks
{
    const string Program = """
        using System;
        using System.Runtime.InteropServices;
        using Il2Native.Runtime;

        public interface IShape { int Area(); }
        public sealed class Square : IShape { public int Side = 2; public int Area() => Side * Side; }
        public sealed class Round : IShape { public int Area() => 3; }

        public static class App
        {
            [Import("host", "notify")] static extern void Notify(int v);
            static int s_sum;
            static IShape s_shape = new Square();

            static void Work(int n)
            {
                for (int i = 0; i < n; i++)
                {
                    s_sum += i * 3;
                    Notify(i);
                }
            }

            [UnmanagedCallersOnly(EntryPoint = "work")]
            static void WorkExport() { Work(3); Console.WriteLine("sum " + s_sum + " area " + s_shape.Area()); }

            static int s_k = 4;
            static int Pow(int n) { int x = 1; for (int i = 0; i < n; i++) x *= 2; return x; }
            static int Aff(int n) { int y = 5; for (int i = 0; i < n; i++) y = 3 * y + 7; return y; }

            static void Main() { Work(2); Console.WriteLine("main " + s_sum + " pow " + Pow(s_k + 1) + " aff " + Aff(s_k - 2)); }
        }
        """;

    const string Hooks = """
        using System;
        public static class Hooks
        {
            public static void Before(int tag) => Console.WriteLine("before " + tag);
            public static void Wrote(object o, int tag) => Console.WriteLine("wrote " + tag + (o == null ? " static" : " instance"));
        }
        """;

    sealed class FeaturesPlugin : IPlugin
    {
        public int InterfaceVersion => 8;
        public string Name => "features";
        public readonly List<string> Findings = [];
        public Exception? Problem;
        public void Run(PluginContext c)
        {
            try { Body(c); } catch (Exception e) { Problem = e; }
        }
        void Body(PluginContext c)
        {
            var app = c.FindType("App") ?? throw new Exception("no App");
            MethodDesc M(string n) => app.GetMethods().Single(m => m.GetName() == n);
            var work = M("Work"); var notify = M("Notify"); var workExport = M("WorkExport");
            var gen = c.AddSource(Hooks, "hooks.g.cs") ?? throw new Exception("hooks do not compile");
            var body = c.BodyOf(work)!;
            var notifyCall = body.Blocks.SelectMany(b => b.Code).Single(n => n.Op == Opc.Call && n.X == notify);
            c.InstrumentBefore(work, notifyCall, PluginContext.Method(gen, "Hooks", "Before"), 7);
            var sum = app.GetFields().Single(f => f.GetName() == "s_sum");
            foreach (var a in c.AccessesOf(sum).Where(a => a.Kind == AccessKind.Write)) c.InstrumentWrite(a, PluginContext.Method(gen, "Hooks", "Wrote"), 9);
            c.CloneWithSuppressedImports(workExport, [notify], "work_quiet");
            c.Export(work, "work_raw");
            c.AddCustomSection("il2native.test", [1, 2, 3, 4]);
            byte[] temporary = [0, 127, 200, 255];
            c.AddCustomSection("il2native.transferred", temporary);
            Array.Fill(temporary, (byte)42);
            c.Report(PluginSeverity.Warning, "T001", "a call to the host", work, notifyCall);

            // what the analyses say
            var pos = c.PositionOf(work, notifyCall);
            Findings.Add($"position {Path.GetFileName(pos?.File)}:{pos?.Line}");
            Findings.Add("exports " + string.Join(",", c.Exports.Keys.Order()));
            var loops = c.ControlFlowOf(work)!.Loops;
            Findings.Add("loops " + loops.Count);
            var rules = c.LoopRules(work);
            Findings.Add("loop rules " + string.Join("; ", rules.Select(r => $"{r.Kind} step {(r.Step != null ? c.ExpressionText(work, r.Step) : "-")}")));
            foreach (var n in new[] { "Pow", "Aff" })
                Findings.Add($"{n} rules " + string.Join("; ", c.LoopRules(M(n)).Select(r => $"{r.Kind} factor {(r.Factor != null ? c.ExpressionText(M(n), r.Factor) : "-")} step {(r.Step != null ? c.ExpressionText(M(n), r.Step) : "-")} [{r.Formula}]")));
            var shapeCall = c.BodyOf(workExport)!.Blocks.SelectMany(b => b.Code).Single(n => n.Op == Opc.Call && n.X is MethodDesc md && md.GetName() == "Area");
            Findings.Add("targets " + string.Join(",", c.CallTargets(shapeCall).Select(PluginContext.MethodName)));
            Findings.Add("callees of Work " + string.Join(",", c.Callees(work).Select(PluginContext.MethodName)));
            Findings.Add("callers of Work " + string.Join(",", c.CallersOf(work).Select(s => PluginContext.MethodName(s.Caller)).Order()));
            Findings.Add("threaded " + c.Threads.Threaded);
            Findings.Add("constructed " + string.Join(",", c.ConstructedTypes.Where(t => t.ToString()!.Contains("Square") || t.ToString()!.Contains("Round")).Select(t => t.ToString())) + " reach Square.Area " + c.ReachableMethods.Any(m => m.GetName() == "Area" && m.OwningType.ToString()!.Contains("Square")));
            var du = c.DefUseOf(work)!;
            Findings.Add("uses of the call's operand " + du.UsesOf(notifyCall.A[0]).Count);
            var paths = c.PathConditions(work, notifyCall);
            Findings.Add("paths " + string.Join("|", paths.Select(p => PluginContext.MethodName(p.Root) + ":" + p.Start + ":" + p.Conditions.Count)));
            Findings.Add("reachable Round.Area " + c.ReachableMethods.Any(m => m.GetName() == "Area" && m.OwningType.ToString()!.Contains("Round")));
        }
    }

    // (a threaded program: the worker reads and writes s_shared; s_mainOnly and the box Main keeps to itself no worker sees)
    const string ThreadedProgram = """
        using System;
        using System.Threading;

        public sealed class Box { public int V; }

        public static class TApp
        {
            static int s_shared;
            static int s_mainOnly;

            static void Worker() { for (int i = 0; i < 3; i++) Interlocked.Add(ref s_shared, i); }

            static int MainOnly() => s_mainOnly + 1;
            static int Shared() => Volatile.Read(ref s_shared) + 1;
            static int Mine() { var b = new Box(); b.V = s_mainOnly; return b.V * 2; }

            static void Main()
            {
                s_mainOnly = 5;
                var t = new Thread(Worker);
                t.Start();
                t.Join();
                Console.WriteLine("t " + MainOnly() + " " + Shared() + " " + Mine());
            }
        }
        """;

    sealed class ThreadsPlugin : IPlugin
    {
        public int InterfaceVersion => 8;
        public string Name => "threads";
        public readonly List<string> Findings = [];
        public Exception? Problem;
        public void Run(PluginContext c) { try { Body(c); } catch (Exception e) { Problem = e; } }
        void Body(PluginContext c)
        {
            var app = c.FindType("TApp") ?? throw new Exception("no TApp");
            MethodDesc M(string n) => app.GetMethods().Single(m => m.GetName() == n);
            FieldDesc F(string n) => app.GetFields().Single(f => f.GetName() == n);
            Node Ret(MethodDesc m) => c.BodyOf(m)!.Blocks.SelectMany(b => b.Code).Single(n => n.Op == Opc.Ret).A[0];
            Findings.Add("threaded " + c.Threads.Threaded);
            Findings.Add("worker touches s_shared " + c.Threads.WorkerTouches(F("s_shared")));
            Findings.Add("worker touches s_mainOnly " + c.Threads.WorkerTouches(F("s_mainOnly")));
            Findings.Add("worker runs Worker " + c.Threads.WorkerRuns(M("Worker")));
            Findings.Add("worker runs MainOnly " + c.Threads.WorkerRuns(M("MainOnly")));
            Findings.Add("MainOnly scheduling-dependent " + c.Threads.IsSchedulingDependent(M("MainOnly"), Ret(M("MainOnly"))));
            Findings.Add("Shared scheduling-dependent " + c.Threads.IsSchedulingDependent(M("Shared"), Ret(M("Shared"))));
            var mine = M("Mine");
            var box = c.BodyOf(mine)!.Blocks.SelectMany(b => b.Code).First(n => n.Op == Opc.NewObj);
            Findings.Add("Mine's box may escape " + c.Threads.MayEscape(mine, box));
            Findings.Add("Mine scheduling-dependent " + c.Threads.IsSchedulingDependent(mine, Ret(mine)));
        }
    }

    sealed class OldPlugin : IPlugin
    {
        public int InterfaceVersion => 7;
        public string Name => "old";
        public void Run(PluginContext c) { }
    }

    public static void Run(Checks c)
    {
        c.Section("plugins: the interface's parts against a small program");
        var fw = RuntimePrograms.Dir();
        if (fw == null) { c.Info("no artifacts/framework (node tools/build-corelib.mjs): skipped"); return; }
        var refs = Directory.GetFiles(fw, "*.dll");
        var dll = Build.Compile("plugfeat", [Program], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray());
        (IlCompiler, MethodDesc) Make(IPlugin? plugin)
        {
            var ctx = new IlContext(TestConfiguration.Browser32);
            ctx.AddAssemblies(refs.Append(dll));
            ctx.SetCoreLib();
            var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget(), checkedBuild: EndToEnd.s_checked);
            if (plugin != null) comp.Plugins.Add(plugin);
            if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
            return (comp, ctx.Load("plugfeat").EntryPoint!);
        }

        // a library's plugins are found by the loader (the test assembly has the sample's)
        c.True("the loader finds the plugins of a library", Il2Native.IL.Plugins.PluginLoader.Load(typeof(InvisibleApi.InvisiblePlugin).Assembly.Location).Any(p => p is InvisibleApi.InvisiblePlugin));

        // a plugin of another interface version is refused
        {
            var (comp, entry) = Make(new OldPlugin());
            string? refused = null;
            try { comp.Compile(entry); } catch (InvalidOperationException e) { refused = e.Message; }
            c.True("a plugin written against interface version 7 is refused" + (refused == null ? "" : ""), refused != null && refused.Contains("interface version 7"));
        }

        var plugin = new FeaturesPlugin();
        var (pc, pentry) = Make(plugin);
        byte[] wasm;
        try { wasm = pc.Compile(pentry); }
        catch (Exception e) { c.True("the program compiles with the plugin: " + e.Message, false); return; }
        if (plugin.Problem != null) { c.True("the plugin ran: " + plugin.Problem, false); return; }
        foreach (var f in plugin.Findings) c.Info(f);
        var file = Path.Combine(Build.Dir, "plugfeat.wasm");
        Directory.CreateDirectory(Build.Dir);
        File.WriteAllBytes(file, wasm);

        string RunExport(string export)
        {
            var psi = new ProcessStartInfo("node", [Path.Combine(EndToEnd.RepoRoot, "host", "run.mjs"), file, export]) { RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync(); var er = p.StandardError.ReadToEndAsync();
            p.WaitForExit(60_000);
            return (o.Result + er.Result).Replace("\r\n", "\n");
        }
        c.Eq("main: hooks before the import call and after the write, the import called",
            RunExport("main"), "wrote 9 static\nbefore 7\n[engine] host.notify(0)\nwrote 9 static\nbefore 7\n[engine] host.notify(1)\nmain 3 pow 32 aff 73\n");
        c.Eq("an export of the program: the import is called",
            RunExport("work"), "wrote 9 static\nbefore 7\n[engine] host.notify(0)\nwrote 9 static\nbefore 7\n[engine] host.notify(1)\nwrote 9 static\nbefore 7\n[engine] host.notify(2)\nsum 9 area 4\n");
        c.Eq("the clone with the import suppressed: the same work, the import not called, the hooks still run",
            RunExport("work_quiet"), "wrote 9 static\nbefore 7\nwrote 9 static\nbefore 7\nwrote 9 static\nbefore 7\nsum 9 area 4\n");
        c.Eq("an export again after the clone: the suppression is let go",
            RunExport("work"), "wrote 9 static\nbefore 7\n[engine] host.notify(0)\nwrote 9 static\nbefore 7\n[engine] host.notify(1)\nwrote 9 static\nbefore 7\n[engine] host.notify(2)\nsum 9 area 4\n");
        var text = Encoding.Latin1.GetString(wasm);
        c.True("the custom section is in the module", text.Contains("il2native.test"));
        byte[] expectedSection = [.. Encoding.UTF8.GetBytes("il2native.transferred"), 0, 127, 200, 255];
        c.True("the published section retains its declared bytes after the plugin reuses its buffer",
            wasm.AsSpan().IndexOf(expectedSection) >= 0);
        c.True("an existing method exported under a name", text.Contains("work_raw"));
        int line = Program.Split('\n').ToList().FindIndex(l => l.Contains("Notify(i);")) + 1;
        c.True($"the warning carries the source position (got: {string.Join(" | ", pc.Warnings.Where(w => w.Contains("T001")))})", pc.Warnings.Any(w => w.Contains("T001") && w.Contains($"plugfeat0.cs({line},")));
        c.True("the position of the call: " + plugin.Findings[0], plugin.Findings[0] == $"position plugfeat0.cs:{line}");
        c.True("one loop in Work, one rule: i += 1", plugin.Findings.Contains("loops 1") && plugin.Findings.Any(f => f.StartsWith("loop rules Add step 1")));
        c.True("Pow's loop: x *= 2 is a multiplication by 2", plugin.Findings.Any(f => f.StartsWith("Pow rules") && f.Contains("Multiply factor 2")));
        c.True("Aff's loop: y = 3*y + 7 is affine, factor 3 step 7", plugin.Findings.Any(f => f.StartsWith("Aff rules") && f.Contains("Affine factor 3 step 7")));
        c.True("an interface call has only the constructed type's target", plugin.Findings.Contains("targets Square.Area"));
        c.True("Round.Area is not reachable (Round is never made)", plugin.Findings.Contains("reachable Round.Area False"));
        c.True("no thread: not threaded", plugin.Findings.Contains("threaded False"));
        c.True("the exports are found", plugin.Findings.Contains("exports work"));

        // thread escape and scheduling-dependent values (SPEC 12.1): the compile's own thread escape analysis answers; the
        // conservative answers (IL2NATIVE_NO_PLUGIN_THREAD_ESCAPE=1, the rule broken) say a static only Main touches is shared
        var tdll = Build.Compile("plugthreads", [ThreadedProgram], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray());
        List<string>? Threads()
        {
            var ctx = new IlContext(TestConfiguration.Browser32);
            ctx.AddAssemblies(refs.Append(tdll));
            ctx.SetCoreLib();
            var tp = new ThreadsPlugin();
            var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget(), checkedBuild: EndToEnd.s_checked);
            comp.Plugins.Add(tp);
            if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
            try { comp.Compile(ctx.Load("plugthreads").EntryPoint!); }
            catch (Exception e) { c.True("the threaded program compiles with the plugin: " + e.Message, false); return null; }
            if (tp.Problem != null) { c.True("the threads plugin ran: " + tp.Problem, false); return null; }
            return tp.Findings;
        }
        if (Threads() is { } tf)
        {
            foreach (var f in tf) c.Info(f);
            c.True("threaded: a worker is started", tf.Contains("threaded True"));
            c.True("the worker touches s_shared", tf.Contains("worker touches s_shared True"));
            c.True("no worker touches s_mainOnly", tf.Contains("worker touches s_mainOnly False"));
            c.True("a worker runs Worker", tf.Contains("worker runs Worker True"));
            c.True("no worker runs MainOnly", tf.Contains("worker runs MainOnly False"));
            c.True("a load of s_mainOnly does not depend on scheduling", tf.Contains("MainOnly scheduling-dependent False"));
            c.True("a load of s_shared depends on scheduling", tf.Contains("Shared scheduling-dependent True"));
            c.True("a box Main's callee keeps to itself does not escape", tf.Contains("Mine's box may escape False"));
            c.True("a value through the local box does not depend on scheduling", tf.Contains("Mine scheduling-dependent False"));
        }
        var oldNo = Environment.GetEnvironmentVariable("IL2NATIVE_NO_PLUGIN_THREAD_ESCAPE");
        Environment.SetEnvironmentVariable("IL2NATIVE_NO_PLUGIN_THREAD_ESCAPE", "1");
        try
        {
            if (Threads() is { } cf)
            {
                c.True("rule broken (IL2NATIVE_NO_PLUGIN_THREAD_ESCAPE=1): a load of s_mainOnly is answered scheduling-dependent", cf.Contains("MainOnly scheduling-dependent True"));
                c.True("rule broken: the static only Main touches is answered as a worker's", cf.Contains("worker touches s_mainOnly True"));
            }
        }
        finally { Environment.SetEnvironmentVariable("IL2NATIVE_NO_PLUGIN_THREAD_ESCAPE", oldNo); }
    }
}
