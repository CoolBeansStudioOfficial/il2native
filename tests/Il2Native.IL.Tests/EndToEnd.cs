using System.Diagnostics;
using Il2Native.IL.Lower;
using Il2Native.IL.Types;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Tests;

/// <summary>Small programs (Programs/*.cs) compiled from IL through the existing back end and run under host/run.mjs;
/// their output must equal the same program's under .NET.</summary>
static class EndToEnd
{
    public static string RepoRoot
    {
        get
        {
            // (IL2NATIVE_REPO=dir: the repository, for a test build outside the tree, dotnet build -o elsewhere)
            if (Environment.GetEnvironmentVariable("IL2NATIVE_REPO") is { Length: > 0 } repo)
                return File.Exists(Path.Combine(repo, "host", "run.mjs")) ? Path.GetFullPath(repo) : throw new Exception("IL2NATIVE_REPO=" + repo + " has no host/run.mjs");
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "host", "run.mjs"))) return d.FullName;
            throw new Exception("the repository's host/run.mjs is not found above " + AppContext.BaseDirectory);
        }
    }

    /// <summary>Compiles a program (against the stub CoreLib) to a module; its bytes.</summary>
    public static byte[] Compile(string name, string source, List<string>? warnings = null)
    {
        var lib = Build.CoreLib();
        var prog = Build.Program(name, source);
        var ctx = new IlContext();
        ctx.AddAssemblies([lib, prog]);
        ctx.SetCoreLib();
        var m = ctx.Load(name);
        var entry = m.EntryPoint ?? throw new Exception(name + " has no entry point");
        var c = new IlCompiler(ctx) { Checked = s_checked };
        c.LiveCounter = ctx.SystemModule.GetType("Il2Native.Runtime"u8, "Rt"u8).GetMethods().First(x => x.GetName() == "get_LiveBlocks");
        var bytes = c.Compile(entry);
        warnings?.AddRange(c.Warnings);
        return Dump(name, bytes);
    }

    /// <summary>IL2NATIVE_IL_CHECKED=1: every program compiled as the checked build (Lower/Checks.cs), as framework mode does.</summary>
    internal static readonly bool s_checked = Environment.GetEnvironmentVariable("IL2NATIVE_IL_CHECKED") == "1";

    /// <summary>noBlock: the host of a browser page's main thread (host/run.mjs --no-block: the host's event loop drives the
    /// module, Boundary/EventLoop.cs).</summary>
    public static string Run(byte[] wasm, string name, bool live = true, bool noBlock = false)
    {
        long t0 = Stopwatch.GetTimestamp();
        try { return RunCore(wasm, name, live, noBlock); }
        finally { JobStats.Add(ref JobStats.NodeTicks, t0); System.Threading.Interlocked.Increment(ref JobStats.NodeCount); }
    }

    static string RunCore(byte[] wasm, string name, bool live, bool noBlock)
    {
        var file = Path.Combine(Build.Dir, name + ".wasm");
        File.WriteAllBytes(file, wasm);
        // (UTF-8 both ways: the host writes UTF-8, and a program's text beyond ASCII is compared as the oracle has it)
        var psi = new ProcessStartInfo("node", noBlock ? [Path.Combine(RepoRoot, "host", "run.mjs"), file, "--no-block"] : [Path.Combine(RepoRoot, "host", "run.mjs"), file]) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
        if (live) { psi.Environment["IL2NATIVE_PRINT_LIVE"] = "1"; psi.Environment["IL2NATIVE_PRINT_LIVE_TYPES"] = "1"; }
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        LastExitCode = null;
        if (!p.WaitForExit(60_000)) { p.Kill(); return "(timed out)"; }
        LastExitCode = p.ExitCode;
        // (an unhandled exception: the host's report, as .NET prints its first line: the oracle's has no stack, Build.Oracle)
        var err = WithoutStack(stderr.Result.Replace("\r\n", "\n"));
        return TakeHeapReport(stdout.Result.Replace("\r\n", "\n") + err);
    }

    /// <summary>The exit code of the last module run (null: it did not end in time).</summary>
    public static int? LastExitCode;

    /// <summary>A process's stderr without the stack of an unhandled exception's report (the lines that start "   at " after the
    /// report's first line): the module's and .NET's frames are not compared.</summary>
    internal static string WithoutStack(string err)
    {
        if (!err.Contains("Unhandled exception. ", StringComparison.Ordinal)) return err;
        var kept = new List<string>();
        bool inReport = false;
        foreach (var line in err.Split('\n'))
        {
            if (line.StartsWith("Unhandled exception. ", StringComparison.Ordinal)) inReport = true;
            else if (inReport && line.StartsWith("   at ", StringComparison.Ordinal)) continue;
            else inReport = false;
            kept.Add(line);
        }
        return string.Join("\n", kept);
    }

    /// <summary>What the heap report's mark pass said of the last module run: the live objects the statics reach and those they do
    /// not (by type), and the threads still running (their stacks and thread statics are no root of the pass).</summary>
    public sealed record ReachReport(int Reachable, int Unreachable, int Threads, List<string> Types);
    public static ReachReport? LastReach;

    /// <summary>IL2NATIVE_LEAK_CHECK=0: the programs are not compiled with the heap report, and not checked for live objects the statics
    /// do not reach. On otherwise: a program that ends with a live object nothing reaches (and no thread running that could hold
    /// it) has leaked it, whatever its "// live: n" says of the objects it counts.</summary>
    public static readonly bool LeakCheckOn = Environment.GetEnvironmentVariable("IL2NATIVE_LEAK_CHECK") != "0";

    /// <summary>The "memstats " lines out of a run's output (a module built with the heap report prints them at exit), the mark pass's
    /// result kept in LastReach.</summary>
    static string TakeHeapReport(string output)
    {
        LastReach = null;
        if (!output.Contains("memstats ", StringComparison.Ordinal)) return output;
        var keep = new System.Text.StringBuilder();
        var types = new List<string>();
        ReachReport? r = null;
        foreach (var line in output.Split('\n'))
        {
            if (!line.StartsWith("memstats ", StringComparison.Ordinal)) { keep.Append(line).Append('\n'); continue; }
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^memstats reach: objects reachable from the statics (\d+), not reachable (\d+).*threads still running (\d+)");
            if (m.Success) r = new ReachReport(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), types);
            else if (line.StartsWith("memstats unreachable type ", StringComparison.Ordinal)) types.Add(line["memstats unreachable type ".Length..]);
        }
        LastReach = r;
        return keep.Length > 0 ? keep.ToString(0, keep.Length - 1) : "";
    }

    /// <summary>A program's heap at exit: every live object is reachable from the statics, unless a thread still runs (a thread pool's idle
    /// workers hold objects on their stacks and in their thread statics, which the pass does not follow).</summary>
    public static void LeakCheck(Checks c, string name)
    {
        if (!LeakCheckOn || LastReach is not { } r) return;
        var detail = r.Unreachable == 0 ? "" : $" ({r.Unreachable} are not, with {r.Threads} threads still running: {string.Join(", ", r.Types.GroupBy(t => t).Select(g => g.Key + (g.Count() > 1 ? " x" + g.Count() : "")).Take(6))})";
        c.True($"{name}: every live object is reachable from the statics at exit{detail}", r.Unreachable == 0);
    }

    public static void Run(Checks c)
    {
        c.Section("end to end: programs from IL under host/run.mjs, against .NET");
        var dir = Build.Here("Programs");
        foreach (var file in Directory.GetFiles(dir, "*.cs").OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!c.WantsProgram(name)) continue;
            RunStubProgram(c, file);
        }
    }

    /// <summary>One program of Programs/*.cs (against the stub CoreLib): what Run does for each, and the parallel runner's worker for one job.</summary>
    internal static void RunStubProgram(Checks c, string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var src = File.ReadAllText(file);
        string expected, actual;
        Step?.Invoke("oracle");
        try { expected = Build.Oracle(name, src); }
        catch (Exception e) { c.True($"{name}: the oracle ran ({e.Message})", false); return; }
        // the leak check: what the program's statics (or an exception that escaped) keep, as its "// live: n" says
        int expectLive = src.Split('\n').FirstOrDefault(l => l.StartsWith("// live: ")) is { } ll ? int.Parse(ll[9..].Trim()) : 0;
        int live = -1;
        try
        {
            Step?.Invoke("compile");
            var wasm = Compile(name, src);
            Step?.Invoke("run");
            actual = Run(wasm, name);
            int at = actual.LastIndexOf("live: ", StringComparison.Ordinal);
            if (at >= 0) { live = int.Parse(actual[(at + 6)..].Trim()); actual = actual[..at]; }
            c.Info($"{name}: {wasm.Length} bytes, {live} blocks live at the end");
        }
        catch (Exception e) { actual = "(compile failed) " + e.Message; }
        if (live >= 0) c.Eq($"{name}: blocks live at the end (no leak, nothing freed twice)", live, expectLive);
        if (actual != expected)
        {
            c.True(name, false);
            Console.WriteLine("     expected:\n" + Indent(expected) + "     actual:\n" + Indent(actual));
        }
        else c.True(name, true);
    }

    /// <summary>The framework directory (the IL CoreLib and the stock libraries): IL2NATIVE_FRAMEWORK, else the repository's
    /// artifacts/framework (node tools/build-corelib.mjs); null when there is none.</summary>
    public static string? FrameworkDir()
    {
        var d = Environment.GetEnvironmentVariable("IL2NATIVE_FRAMEWORK") ?? Path.Combine(RepoRoot, "artifacts", "framework");
        return File.Exists(Path.Combine(d, "System.Private.CoreLib.dll")) ? d : null;
    }

    /// <summary>The compiler's state a program's checks read (the module's types by header id, the program's own module, the thread
    /// escape), from the in-process compile of the program (CompileInProcess); empty when the program has no such check.</summary>
    public record struct CompileState(IReadOnlyDictionary<int, Internal.TypeSystem.TypeDesc> Types, object? Program, Il2Native.IL.Memory.ThreadEscape? Escape)
    {
        public static readonly CompileState None = new(new Dictionary<int, Internal.TypeSystem.TypeDesc>(), null, null);
    }

    /// <summary>The comments of a program whose check reads the compiler's state, which no module and no command line shows (RunProgram
    /// below): such a program is compiled in process too, after the compiler compiled ahead of time made its module. A new comment of
    /// that kind is added here.</summary>
    static readonly string[] s_stateComments = ["// owners: ", "// idiom: ", "// decoder idiom: ", "// console text: ", "// typed holes: ", "// escape: ",
        "// thread-class: ", "// monitor-local: ", "// groups: ", "// tokens: ", "// worker-statics: ", "// shared-fields: ", "// shared-addresses: ",
        "// immortal-instances: ", "// atomic-counts: ", "// no-immortal-counts: ", "// worker-runs: "];

    /// <summary>Whether a program's checks read the compiler's state: one of the comments above, or the objects left at exit counted by
    /// type (a cycle or thread program's "// live: n", programTypes), whose type ids only the compile's type table names.</summary>
    internal static bool NeedsState(IEnumerable<string> lines, bool programTypes, bool counted) =>
        programTypes && (counted || Environment.GetEnvironmentVariable("IL2NATIVE_IL_COUNT_OBJECTS") == "1") || lines.Any(l => s_stateComments.Any(a => l.StartsWith(a, StringComparison.Ordinal)));

    /// <summary>The program's references in the framework directory, CoreLib last (as Build.Compile is given them).</summary>
    static string[] FrameworkReferences(string dir) => Directory.GetFiles(dir, "*.dll").Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(dir, "System.Private.CoreLib.dll")).ToArray();

    /// <summary>A program against the framework (the real CoreLib), compiled by the compiler compiled ahead of time (AotCompiler) as the
    /// program's comments configure it; its module's bytes. With `state`, compiled in process as well (CompileInProcess), for the checks
    /// that read the compiler's state: that compile's module must be the same, byte for byte (a check of its own).</summary>
    internal static byte[] CompileOnFramework(Checks c, string dir, string name, string source, bool countObjects, bool state, out CompileState info)
    {
        Step?.Invoke("compile: C# to IL");
        // (the assembly alone in a directory of its own: the command line takes every assembly next to the main one into the program)
        var dll = Build.Compile(name, [source], FrameworkReferences(dir), dir: Path.Combine(Build.Dir, "prog", name));
        Step?.Invoke("compile: il2native");
        // ("// keep-metadata: Name": the project setting that keeps an assembly's or a type's metadata whole, --keep-metadata)
        var keep = source.Split('\n').Select(l => l.TrimEnd()).Where(l => l.StartsWith("// keep-metadata: ", StringComparison.Ordinal)).Select(l => l["// keep-metadata: ".Length..]).ToList();
        // ("// gc-stress": the build counts each allocation as a collection, --gc-stress)
        bool stress = source.Contains("// gc-stress", StringComparison.Ordinal);
        // ("// no-threads": the build has one thread, --no-threads: timers and the pool's work run when it waits)
        // ("// no-block": the same build, run on the host of a page's main thread, whose event loop drives it: RunPrograms)
        bool noThreads = source.Contains("// no-threads", StringComparison.Ordinal) || source.Contains("// no-block", StringComparison.Ordinal);
        var env = new Dictionary<string, string>();
        // (the leak check: the objects counted, il2native_live (IlCompiler.CountObjects reads IL2NATIVE_IL_COUNT_OBJECTS); the module prints
        // the heap report at exit, whose mark pass says which live objects the statics reach (Constants.MemStats, IL2NATIVE_MEMSTATS))
        if (countObjects) env["IL2NATIVE_IL_COUNT_OBJECTS"] = "1";
        if (LeakCheckOn) env["IL2NATIVE_MEMSTATS"] = "1";
        // (the module beside the files the command line writes for it: a framework library's native side module, libSystem.IO.Compression.Native's Brotli)
        var bytes = Dump("fw." + name, AotCompiler.Compile(dll, Path.Combine(Build.Dir, name + ".wasm"), dir, s_checked, noThreads, stress, keep, env));
        info = CompileState.None;
        if (state)
        {
            Step?.Invoke("compile: in process, the compiler's state");
            long t0 = Stopwatch.GetTimestamp();
            var again = CompileInProcess(dir, dll, name, source, countObjects, keep, stress, noThreads, out info);
            JobStats.Add(ref JobStats.StateTicks, t0); Interlocked.Increment(ref JobStats.StateCount);
            int diff = again.AsSpan().CommonPrefixLength(bytes);
            c.True($"{name}: the in-process compile, whose state the checks read, made the same module ({again.Length} B against {bytes.Length} B{(diff < Math.Min(again.Length, bytes.Length) ? $", first difference at byte {diff}" : "")})", again.AsSpan().SequenceEqual(bytes));
        }
        return bytes;
    }

    /// <summary>The program's assembly compiled in this process, as the suite compiled every program before T2: its module's bytes, and the
    /// compiler's state the checks read.</summary>
    static byte[] CompileInProcess(string dir, string dll, string name, string source, bool countObjects, List<string> keep, bool stress, bool noThreads, out CompileState info)
    {
        var refs = Directory.GetFiles(dir, "*.dll");
        var ctx = new IlContext();
        ctx.AddAssemblies(refs.Append(dll));
        ctx.SetCoreLib();
        var module = ctx.Load(name);
        var entry = module.EntryPoint!;
        var comp = new IlCompiler(ctx) { Checked = s_checked, KeepEscape = true };
        if (countObjects) comp.CountObjects = true;
        comp.KeepMetadata.AddRange(keep);
        if (File.Exists(Path.Combine(dir, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(dir, "il2native.natives.txt"));
        var oldStress = Environment.GetEnvironmentVariable("IL2NATIVE_GC_STRESS");
        if (stress) Environment.SetEnvironmentVariable("IL2NATIVE_GC_STRESS", "1");
        byte[] bytes;
        bool oldNoThreads = IlCompiler.NoThreads;
        if (noThreads) IlCompiler.NoThreads = true;
        bool oldMemStats = Il2Native.IL.Ir.Constants.MemStats;
        if (LeakCheckOn) Il2Native.IL.Ir.Constants.MemStats = true;
        try { bytes = comp.Compile(entry); }
        finally { if (stress) Environment.SetEnvironmentVariable("IL2NATIVE_GC_STRESS", oldStress); IlCompiler.NoThreads = oldNoThreads; Il2Native.IL.Ir.Constants.MemStats = oldMemStats; }
        // (not dumped: the module dumped is the compiler's compiled ahead of time; nor its lowered list, which the next dump would take)
        IlCompiler.LastLowered = null;
        info = new CompileState(comp.FinalTypes, module, comp.FinalEscape);
        return bytes;
    }

    /// <summary>IL2NATIVE_IL_TESTS_DUMP=dir: every module the tests compile is also written there by name (to compare two
    /// compilers' output byte for byte).</summary>
    public static byte[] Dump(string name, byte[] wasm)
    {
        if (Environment.GetEnvironmentVariable("IL2NATIVE_IL_TESTS_DUMP") is { Length: > 0 } d) { Directory.CreateDirectory(d); File.WriteAllBytes(Path.Combine(d, name + ".wasm"), wasm); if (IlCompiler.LastLowered is { } l) { File.WriteAllLines(Path.Combine(d, name + ".funcs"), l); IlCompiler.LastLowered = null; } }
        return wasm;
    }

    /// <summary>The programs of FrameworkPrograms/*.cs (the IL features the NetWasm suite's failures came down to, each
    /// its smallest repro), compiled against the real CoreLib and run under host/run.mjs; .NET is the oracle.</summary>
    public static void RunFramework(Checks c) =>
        RunPrograms(c, "FrameworkPrograms", "end to end on the IL CoreLib: FrameworkPrograms against .NET", all: false);

    /// <summary>The old suite's cycle tests (CyclePrograms/*.cs), run like FrameworkPrograms. Only
    /// with the filter "cycles", so the default run is unchanged. "// live: n" counts the objects of the program's own
    /// types left at exit (types defined in the test program, not
    /// the library's, whose statics differ from .NET's by design): 0, but for what the program's statics hold; and the
    /// output must equal .NET's.</summary>
    public static void RunCycles(Checks c) =>
        RunPrograms(c, "CyclePrograms", "cycle groups: CyclePrograms (the old suite's cycle tests) against .NET", all: true, programTypes: true);

    /// <summary>The old suite's thread tests (ThreadPrograms/*.cs), run like FrameworkPrograms, by
    /// the filter "threads" (all) or a program's name.</summary>
    public static void RunThreads(Checks c, string only) =>
        RunPrograms(c, "ThreadPrograms", "threads: ThreadPrograms (the old suite's thread tests) against .NET", all: only.Length == 0, only, programTypes: true);

    static void RunPrograms(Checks c, string dirName, string section, bool all, string only = "", bool programTypes = false)
    {
        c.Section(section);
        var fw = FrameworkDir();
        if (fw == null) { c.Info("no framework (node tools/build-corelib.mjs, or IL2NATIVE_FRAMEWORK): skipped"); return; }
        foreach (var file in Directory.GetFiles(Build.Here(dirName), "*.cs").Concat(Directory.GetFiles(Build.Here(dirName), "*.il")).OrderBy(f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!all && !c.WantsProgram(name)) continue;
            if (only.Length > 0 && !name.StartsWith(only)) continue;
            if (all && !Checks.InShard(name)) continue;
            if (all && Environment.GetEnvironmentVariable("IL2NATIVE_ONLY") is { Length: > 0 } onlyEnv && !onlyEnv.Split(',').Any(o => name.StartsWith(o))) continue;
            RunProgram(c, fw, file, programTypes);
        }
    }

    /// <summary>The time a program's steps took, in milliseconds: its oracle, its compile (Roslyn and il2native) and its module's run
    /// (IL2NATIVE_TEST_TIMES=1 prints them; the parallel runner, tools/il-tests.mjs, schedules by them).</summary>
    internal static (long Oracle, long Compile, long Run) Times;

    /// <summary>The step of a program that starts now ("oracle", "compile: C# to IL", "compile: il2native", "run"): the parallel
    /// runner's worker says it to the runner (Program.cs Worker), which names it in a timed-out job's record (tools/il-tests.mjs).
    /// Null outside a worker.</summary>
    internal static Action<string>? Step;

    /// <summary>One program of a framework directory (FrameworkPrograms, CyclePrograms, ThreadPrograms) against .NET: what
    /// RunPrograms does for each, and the parallel runner's worker for one job (Program.cs "worker").</summary>
    internal static void RunProgram(Checks c, string fw, string file, bool programTypes)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var clock = Stopwatch.StartNew();
        Times = (0, 0, 0);
        var src = File.ReadAllText(file);
        // (a program that reads IL2NATIVE_TEST_SERVER talks to tools/net-test-server.mjs: started for it, once)
        if (src.Contains("IL2NATIVE_TEST_SERVER", StringComparison.Ordinal)) NetTestServer.Ensure();
        // ("// plan: only": a program whose output depends on the memory model's plan; the naive plan
        // (IL2NATIVE_MEM_NAIVE=1) is the baseline that leaks there. "// live: n": with the plan, the objects live at exit, counted)
        var lines = src.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (lines.Contains("// plan: only") && !Il2Native.IL.Memory.Pipeline.Planned) { c.Info($"{name}: naive mode (IL2NATIVE_MEM_NAIVE=1): skipped"); return; }
        int expectLive = lines.FirstOrDefault(l => l.StartsWith("// live: ")) is { } ll ? int.Parse(ll[9..].Trim()) : -1;
        // ("// live-uncounted: A, B": the program's types whose objects live at exit are reported but not counted in "// live: n",
        // because their number is not the same on every run (a merge timed by threads); the test that expects
        // them is the open item's own done-condition)
        var uncounted = lines.Where(l => l.StartsWith("// live-uncounted: ")).SelectMany(l => l[19..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToList();
        string expected, actual;
        // ("// expect: text": the output is this (\n and \uXXXX as a regular expression has them), where .NET's own is not
        // the oracle's to give: Console.Error as a stream of its own, Console.OutputEncoding)
        // ("// oracle: process": .NET runs the program as a process of its own, Build.OracleProcess, and the module's exit
        // code must be .NET's as well)
        bool byProcess = lines.Contains("// oracle: process");
        bool unixOracle = lines.Contains("// oracle: unix");
        var unixOut = string.Concat(lines.Where(l => l.StartsWith("// unix-out: ")).Select(l => System.Text.RegularExpressions.Regex.Unescape(l[13..])));
        int expectedExit = 0;
        Step?.Invoke("oracle");
        try
        {
            if (lines.Where(l => l.StartsWith("// expect: ")).ToList() is { Count: > 0 } ex) expected = string.Concat(ex.Select(l => System.Text.RegularExpressions.Regex.Unescape(l[11..])));
            // ("// oracle: unix": .NET's output on Unix, where the ANSI code page is UTF-8 as in WebAssembly; .NET on Windows marshals
            // ANSI in the system's code page, so there the program's "// unix-out: " lines are what is expected (\n and \uXXXX as
            // a regular expression has them). On Unix the oracle runs, and the lines must equal its output: they cannot go stale)
            else if (unixOracle && OperatingSystem.IsWindows()) expected = unixOut;
            else if (byProcess) (expected, expectedExit) = Build.OracleProcess(name, src);
            else expected = Build.Oracle(name, src);
        }
        catch (Exception e) { c.True($"{name}: the oracle ran ({e.Message})", false); return; }
        if (unixOracle && !OperatingSystem.IsWindows()) c.Eq($"{name}: its // unix-out lines are .NET's output", unixOut, expected);
        Times.Oracle = clock.ElapsedMilliseconds; clock.Restart();
        int live = -1;
        try
        {
            Il2Native.IL.Lower.ConsoleIdiom.Reset(); Il2Native.IL.Ir.Importer.ProgramTypedHole = false;
            // ("// owners: shared A.f, B[]" and "// owners: unique C.g": uniqueness for keys by name, Memory/Owners.cs)
            Il2Native.IL.Memory.OwnerFacts.KeepLast = lines.Any(l => l.StartsWith("// owners: "));
            Il2Native.IL.Memory.OwnerFacts.Last = null;
            // (the compiler's state, for the checks that read it: NeedsState)
            bool needState = NeedsState(lines, programTypes, expectLive >= 0);
            var wasm = CompileOnFramework(c, fw, name, src, expectLive >= 0, needState, out var info);
            Times.Compile = clock.ElapsedMilliseconds; clock.Restart();
            Il2Native.IL.Memory.OwnerFacts.KeepLast = false;
            foreach (var ol in lines.Where(l => l.StartsWith("// owners: ")))
            {
                var words = ol[11..].Split(' ', 2);
                foreach (var kn in words[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    bool? unique = Il2Native.IL.Memory.OwnerFacts.Last?.UniqueByName(kn, info.Program);
                    c.True($"{name}: {kn} is {words[0]} (the owners solve says {(unique == null ? "nothing" : unique.Value ? "unique" : "shared")})", unique == (words[0] == "unique"));
                }
            }
            Il2Native.IL.Memory.OwnerFacts.Last = null;
            // ("// idiom: on|off": the console idiom (Lower/ConsoleIdiom.cs) is applied, or not, to this program)
            if (!Il2Native.IL.Lower.ConsoleIdiom.Off && lines.FirstOrDefault(l => l.StartsWith("// idiom: ")) is { } il && il[10..].Trim().Split(' ')[0] is var want and ("on" or "off"))
                c.Eq($"{name}: the console idiom is {want}", Il2Native.IL.Lower.ConsoleIdiom.Applied ? "on" : "off", want);
            // ("// decoder idiom: on|off": the UTF-8 decoder idiom, the same)
            if (!Il2Native.IL.Lower.ConsoleIdiom.DecoderOff && lines.FirstOrDefault(l => l.StartsWith("// decoder idiom: ")) is { } dl && dl[18..].Trim().Split(' ')[0] is var dwant and ("on" or "off"))
                c.Eq($"{name}: the UTF-8 decoder idiom is {dwant}", Il2Native.IL.Lower.ConsoleIdiom.DecoderApplied ? "on" : "off", dwant);
            // ("// console text: on|off": the console's writers are the platform's text writer (ConsoleIdiom.ApplyText), or the stock StreamWriter)
            if (!Il2Native.IL.Lower.ConsoleIdiom.TextOff && lines.FirstOrDefault(l => l.StartsWith("// console text: ")) is { } ctl && ctl[17..].Trim().Split(" ")[0] is var ctwant and ("on" or "off"))
                c.Eq($"{name}: the console text rule is {ctwant}", Il2Native.IL.Lower.ConsoleIdiom.TextApplied ? "on" : "off", ctwant);
            // ("// typed holes: on|off": the format lowering took a boxed integer or char hole in the program's own code)
            if (lines.FirstOrDefault(l => l.StartsWith("// typed holes: ")) is { } th && th[16..].Trim().Split(' ')[0] is var twant and ("on" or "off"))
                c.Eq($"{name}: typed holes are {twant}", Il2Native.IL.Ir.Importer.ProgramTypedHole ? "on" : "off", twant);
            Step?.Invoke("run");
            actual = Run(wasm, name, noBlock: lines.Contains("// no-block"));
            Times.Run = clock.ElapsedMilliseconds; clock.Restart();
            if (byProcess) c.Eq($"{name}: the exit code is .NET's", LastExitCode, expectedExit);
            LeakCheck(c, name);
            // ("// drop-walked-max: n": built again with IL2NATIVE_DROP_STATS=1, the members that the checks at the drop
            // walked in all, at most n: a bound that keeps them linear in what the program does (test c802, a top whose
            // check failed is not walked again until its number changes; IL2NATIVE_NO_RECHECK_GATE=1: not))
            if (lines.FirstOrDefault(l => l.StartsWith("// drop-walked-max: ")) is { } dw)
            {
                var oldDs = Environment.GetEnvironmentVariable("IL2NATIVE_DROP_STATS");
                Environment.SetEnvironmentVariable("IL2NATIVE_DROP_STATS", "1");
                byte[] dsWasm;
                try { dsWasm = CompileOnFramework(c, fw, name + "_dropstats", src, false, false, out _); }
                finally { Environment.SetEnvironmentVariable("IL2NATIVE_DROP_STATS", oldDs); }
                Step?.Invoke("run (drop stats)");
                var dsOut = Run(dsWasm, name + "_dropstats", live: false);
                var dsm = System.Text.RegularExpressions.Regex.Matches(dsOut, @"drop checks (\d+) walked (\d+)");
                long walked = dsm.Count > 0 ? long.Parse(dsm[^1].Groups[2].Value) : -1, maxWalked = long.Parse(dw[20..].Trim());
                bool gateOff = Environment.GetEnvironmentVariable("IL2NATIVE_NO_RECHECK_GATE") == "1";
                if (gateOff) c.Info($"{name}: IL2NATIVE_NO_RECHECK_GATE=1: the checks at the drop walked {walked} members (the bound {maxWalked} is not asked)");
                else c.True($"{name}: the checks at the drop walked {walked} members, at most {maxWalked}", walked >= 0 && walked <= maxWalked);
            }
            // ("// escape: shared A, B" and "// escape: local C, D": the thread escape analysis's answer for the program's own
            // classes, by name: shared types may be reached by two threads, local ones by no more than one)
            foreach (var el in lines.Where(l => l.StartsWith("// escape: ")))
            {
                var words = el[11..].Split(' ', 2);
                foreach (var tn in words[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var t = info.Types.Values.FirstOrDefault(x => x is Internal.TypeSystem.MetadataType mt && mt.GetName() == tn && x.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program));
                    bool may = t != null && info.Escape != null && info.Escape.MayShare(null, t);
                    c.True($"{name}: {tn} is {words[0]} to threads (the analysis says {(may ? "shared" : "local")})", t != null && info.Escape != null && may == (words[0] == "shared"));
                }
            }
            // ("// thread-class: sendable Job, Result" (or local, shared): the class of the program's class by its allocation sites, the
            // join over them (Sendable objects move between threads only through a proven handoff slot)
            foreach (var cl in lines.Where(l => l.StartsWith("// thread-class: ")))
            {
                var words = cl[17..].Split(' ', 2);
                // (and while the escape is built after lowering took bodies, HandoffBlind: until ProgramSolution.Freeze builds it first)
                bool noHandoff = info.Escape is { HandoffBlind: true };
                if (info.Escape is { HandoffBlind: true } && words[0] == "sendable") c.Info($"{name}: the handoff proof is blind (the escape was built after lowering took bodies): sendable reads as shared");
                var wantClass = words[0] == "sendable" && noHandoff ? "shared" : words[0];
                foreach (var tn in words[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var t = info.Types.Values.FirstOrDefault(x => x is Internal.TypeSystem.MetadataType mt && mt.GetName() == tn && x.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program));
                    var said = t != null && info.Escape != null ? info.Escape.ClassReport(t).ToString().ToLowerInvariant() : "?";
                    c.True($"{name}: {tn} is {wantClass} (the analysis says {said})", said == wantClass);
                }
            }
            // ("// monitor-local: no Box, Gate" (or yes): whether a lock on an object of the class may take the thread's own table
            // (IThreadFacts.MonitorLocal's whole-program condition, Lower/MonitorElision.cs); "no" pins the soundness side)
            foreach (var ml in lines.Where(l => l.StartsWith("// monitor-local: ")))
            {
                var words = ml[18..].Split(' ', 2);
                foreach (var tn in words[1].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var t = info.Types.Values.FirstOrDefault(x => x is Internal.TypeSystem.MetadataType mt && mt.GetName() == tn && x.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program));
                    bool said = t != null && info.Escape != null && info.Escape.MonitorLocalReport(t);
                    c.True($"{name}: a lock on {tn} is {(words[0] == "yes" ? "" : "not ")}elided (the analysis says {(said ? "yes" : "no")})", t != null && info.Escape != null && said == (words[0] == "yes"));
                }
            }
            // ("// groups: local Node" / "// groups: shared Node": the arenas of the class's cycle component are made of objects no two
            // threads reach (Rt.GroupLocalType, no group lock for them), or not; IL2NATIVE_NO_LOCAL_GROUPS=1: shared)
            foreach (var gl in lines.Where(l => l.StartsWith("// groups: ")))
            {
                var words = gl[11..].Split(' ', 2);
                var t = info.Types.Values.FirstOrDefault(x => x is Internal.TypeSystem.MetadataType mt && mt.GetName() == words[1].Trim() && x.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program));
                bool wantLocal = words[0] == "local" && Environment.GetEnvironmentVariable("IL2NATIVE_NO_LOCAL_GROUPS") != "1";
                bool? said = t != null && info.Escape != null ? info.Escape.GroupLocal(t) : null;
                c.True($"{name}: the group of {words[1].Trim()} is {(wantLocal ? "local" : "shared")} to threads (lowering says {(said == true ? "local" : "shared")})", t != null && (said == true) == wantLocal);
            }
            // ("// tokens: Counter 1/3": the allocation-site tokens of the program's class that may be shared, and how many it has,
            // by the site-token solve: the sites of a type are told apart)
            foreach (var tl in lines.Where(l => l.StartsWith("// tokens: ")))
            {
                var words = tl[11..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var t = info.Types.Values.FirstOrDefault(x => x is Internal.TypeSystem.MetadataType mt && mt.GetName() == words[0] && x.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program));
                var (sh, tot) = t != null && info.Escape != null ? info.Escape.TokenReport(t) : (-1, -1);
                c.True($"{name}: {words[0]} has {words[1]} of its allocation sites shared (the analysis says {sh}/{tot})", t != null && $"{sh}/{tot}" == words[1]);
            }
            // ("// worker-statics: System.RuntimeType.s_byId, ...": statics of any module's types, by namespace, type and field name,
            // that the analysis takes for a worker's (what they hold is counted atomically): the statics of code no summary names, as
            // lowering's calls run it (Memory/LoweringCalls.cs); a type the module does not have fails the check)
            foreach (var wl in lines.Where(l => l.StartsWith("// worker-statics: ")))
                foreach (var fn in wl[19..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    int dot = fn.LastIndexOf('.');
                    string tn = fn[..dot], fname = fn[(dot + 1)..];
                    var t = info.Types.Values.OfType<Internal.TypeSystem.MetadataType>().FirstOrDefault(x => x.GetNamespace() + "." + x.GetName() == tn && !x.HasInstantiation);
                    var f = t?.GetFields().FirstOrDefault(x => x.IsStatic && x.GetName() == fname);
                    bool worker = f != null && info.Escape != null && info.Escape.WorkerStatic(f);
                    c.True($"{name}: {fn} is a worker's static (the analysis says {(f == null ? "no such field" : worker ? "a worker's" : "the main thread's alone")})", worker);
                }
            // ("// shared-fields: System.RuntimeType.cache, ...": instance fields of any module's types, by namespace, type and field name, whose
            // slot lowering reaches (a load, a store, an address for Interlocked or Volatile) and always on the shared path: locked loads and
            // stores, atomic operations; a field never reached, or one the module does not have, fails the check)
            foreach (var sl in lines.Where(l => l.StartsWith("// shared-fields: ")))
                foreach (var fn in sl[18..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    int dot = fn.LastIndexOf('.');
                    string tn = fn[..dot], fname = fn[(dot + 1)..];
                    var t = info.Types.Values.OfType<Internal.TypeSystem.MetadataType>().FirstOrDefault(x => x.GetNamespace() + "." + x.GetName() == tn && !x.HasInstantiation);
                    var f = t?.GetFields().FirstOrDefault(x => !x.IsStatic && x.GetName() == fname);
                    bool? shared = f != null && info.Escape != null ? info.Escape.FieldSlotShared(f) : null;
                    c.True($"{name}: the slot of {fn} is always shared (lowering says {(f == null ? "no such field" : shared == null ? "never reached" : shared == true ? "shared" : "plain at least once")})", shared == true);
                }
            // ("// shared-addresses: System.Collections.Concurrent.PaddedHeadAndTail.Head, ...": instance fields of CoreLib's types, by namespace,
            // type and field name, whose address the thread escape takes for memory another thread can reach (KeyMayBeShared), so an
            // Interlocked or Volatile operation through it stays atomic: a struct's field counts when the struct is laid out inside a shared
            // object, references or not (t601: ConcurrentQueueSegment's PaddedHeadAndTail.Head))
            foreach (var al in lines.Where(l => l.StartsWith("// shared-addresses: ")))
                foreach (var fn in al[21..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    int dot = fn.LastIndexOf('.'), tdot = fn.LastIndexOf('.', dot - 1);
                    var any = info.Types.Values.FirstOrDefault();
                    var t = any?.Context.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes(fn[..tdot]), System.Text.Encoding.UTF8.GetBytes(fn[(tdot + 1)..dot]), throwIfNotFound: false) as Internal.TypeSystem.MetadataType;
                    var f = t?.GetFields().FirstOrDefault(x => !x.IsStatic && x.GetName() == fn[(dot + 1)..]);
                    bool shared = f != null && info.Escape != null && info.Escape.KeyMayBeShared(Il2Native.IL.Memory.MemKey.Field(f));
                    c.True($"{name}: the address of {fn} is memory another thread can reach (the analysis says {(f == null ? "no such field" : shared ? "shared" : "one thread's")})", shared);
                }
            // ("// immortal-instances: System.RuntimeType, ...": classes of any module, by namespace and name, that the compiler proves
            // immortal-instance ones (Memory/ImmortalInstances.cs))
            foreach (var iml in lines.Where(l => l.StartsWith("// immortal-instances: ")))
                foreach (var tn in iml[23..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    var t = info.Types.Values.OfType<Internal.TypeSystem.MetadataType>().FirstOrDefault(x => x.GetNamespace() + "." + x.GetName() == tn && !x.HasInstantiation);
                    bool said = t != null && info.Escape != null && info.Escape.ImmortalInstanceType(t);
                    c.True($"{name}: {tn} is an immortal-instance class (the compiler says {(t == null ? "no such type" : said ? "it is" : "it is not")})", t != null && said);
                }
            // ("// atomic-counts: System.RuntimeType.Make, ...": methods of any module's types, by namespace, type and name, every
            // overload, whose counts are all atomic in the threaded build: no value, variable or replaced slot value of theirs is taken
            // for one thread's; a method the module does not have fails the check; a build without threads has no plain counts)
            foreach (var al in lines.Where(l => l.StartsWith("// atomic-counts: ")))
                foreach (var mn in al[18..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    int dot = mn.LastIndexOf('.');
                    string tn = mn[..dot], mname = mn[(dot + 1)..];
                    var t = info.Types.Values.OfType<Internal.TypeSystem.MetadataType>().FirstOrDefault(x => x.GetNamespace() + "." + x.GetName() == tn && !x.HasInstantiation);
                    var ms = t?.GetMethods().Where(x => x.GetName() == mname).ToList() ?? [];
                    bool plain = info.Escape == null || ms.Any(info.Escape.PlainCountIn);
                    c.True($"{name}: the counts of {mn} are atomic (lowering says {(ms.Count == 0 ? "no such method" : plain ? "some are plain" : "atomic")})", ms.Count > 0 && !plain);
                }
            // ("// no-immortal-counts: System.RuntimeType.Make, ...": methods, by namespace, type and name, every overload, in whose lowering
            // no count is of a value whose exact types are all immortal-instance classes (Memory/ImmortalInstances.cs consumer (a): the plan's
            // Retain/Release nodes and lowering's own counts alike).
            foreach (var nl in lines.Where(l => l.StartsWith("// no-immortal-counts: ")))
                foreach (var mn in nl[23..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    int dot = mn.LastIndexOf('.');
                    string tn = mn[..dot], mname = mn[(dot + 1)..];
                    var t = info.Types.Values.OfType<Internal.TypeSystem.MetadataType>().FirstOrDefault(x => x.GetNamespace() + "." + x.GetName() == tn && !x.HasInstantiation);
                    var ms = t?.GetMethods().Where(x => x.GetName() == mname).ToList() ?? [];
                    bool some = info.Escape != null && ms.Any(info.Escape.ImmortalCountIn);
                    c.True($"{name}: {mn} has no count of an immortal instance (lowering says {(ms.Count == 0 ? "no such method" : info.Escape == null ? "no record" : some ? "some" : "none")})", ms.Count > 0 && info.Escape != null && !some);
                }
            // ("// worker-runs: System.RuntimeType.get_TypeId, ...": methods, by namespace, type and name, every overload, that the
            // analysis takes for a worker's to run: a call lowering makes for a worker's method, Memory/LoweringCalls.cs and the late
            // imports' requesters, IlCompiler.CompileMethodCore)
            foreach (var rl in lines.Where(l => l.StartsWith("// worker-runs: ")))
                foreach (var mn in rl[16..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    int dot = mn.LastIndexOf('.');
                    string tn = mn[..dot], mname = mn[(dot + 1)..];
                    var t = info.Types.Values.OfType<Internal.TypeSystem.MetadataType>().FirstOrDefault(x => x.GetNamespace() + "." + x.GetName() == tn && !x.HasInstantiation);
                    var ms = t?.GetMethods().Where(x => x.GetName() == mname).ToList() ?? [];
                    bool runs = info.Escape != null && ms.Any(info.Escape.WorkerRuns);
                    c.True($"{name}: a worker runs {mn} (the analysis says {(ms.Count == 0 ? "no such method" : runs ? "it does" : "it does not")})", runs);
                }
            int lt = actual.LastIndexOf("live-types: ", StringComparison.Ordinal);
            int at = actual.LastIndexOf("live: ", StringComparison.Ordinal);
            if (lt >= 0 && programTypes)
            {
                if (!needState) throw new Exception("the module counted its objects by type, but the program was not compiled in process for the type table (EndToEnd.NeedsState)");
                // (the objects of the program's own types: a type whose definition is in the program's module)
                int end = actual.IndexOf('\n', lt);
                var list = actual[(lt + 12)..(end < 0 ? actual.Length : end)].Trim();
                live = 0;
                var left = new List<string>();
                foreach (var part in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = part.Split(':');
                    if (!info.Types.TryGetValue(int.Parse(kv[0]), out var t)) continue;
                    if (t.GetTypeDefinition() is Internal.TypeSystem.Ecma.EcmaType et && ReferenceEquals(et.Module, info.Program))
                    {
                        var ts = t.ToString();
                        bool not = uncounted.Any(u => ts.EndsWith("]" + u, StringComparison.Ordinal));
                        if (!not) live += int.Parse(kv[1]);
                        left.Add(t + " " + kv[1] + (not ? " (not counted)" : ""));
                    }
                }
                if (left.Count > 0) c.Info($"{name}: left at the end: {string.Join(", ", left)}");
                actual = actual[..lt];
            }
            else if (at >= 0) { if (expectLive >= 0) live = int.Parse(actual[(at + 6)..].Trim()); actual = actual[..(lt >= 0 ? lt : at)]; }
            c.Info($"{name}: {wasm.Length} bytes" + (live >= 0 ? $", {live} objects live at the end" : ""));
        }
        catch (Exception e) { actual = "(compile failed) " + e.Message + (Environment.GetEnvironmentVariable("IL2NATIVE_TRACE") != null ? e.StackTrace : ""); }
        if (expectLive >= 0) c.Eq(programTypes ? $"{name}: objects of the program's types live at the end (no leak)" : $"{name}: objects live at the end (no leak)", live, expectLive);
        if (actual != expected)
        {
            c.True(name, false);
            Console.WriteLine("     expected:\n" + Indent(expected) + "     actual:\n" + Indent(actual));
        }
        else c.True(name, true);
        if (Environment.GetEnvironmentVariable("IL2NATIVE_TEST_TIMES") == "1") c.Info($"{name}: time: oracle {Times.Oracle} ms, compile {Times.Compile} ms, run {Times.Run} ms");
    }

    internal static string Indent(string s) => string.Join("", s.Split('\n').Take(int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_TEST_LINES"), out int tl) ? tl : 40).Select(l => "       | " + l + "\n"));
}

/// <summary>tools/net-test-server.mjs, the local HTTP and WebSocket server of the network programs (f240...): started once, on the
/// first program that names IL2NATIVE_TEST_SERVER, its address put in this process's environment (the oracle runs here, and the
/// module's host inherits it); it ends with this process (its stdin closes).</summary>
static class NetTestServer
{
    static Process? s_server;

    public static void Ensure()
    {
        if (s_server != null) return;
        var psi = new ProcessStartInfo("node", [Path.Combine(EndToEnd.RepoRoot, "tools", "net-test-server.mjs")]) { RedirectStandardOutput = true, RedirectStandardInput = true };
        s_server = Process.Start(psi)!;
        var line = s_server.StandardOutput.ReadLine() ?? throw new Exception("tools/net-test-server.mjs did not start");
        Environment.SetEnvironmentVariable("IL2NATIVE_TEST_SERVER", "http://127.0.0.1:" + line["listening ".Length..].Trim());
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { s_server.Kill(); } catch { } };
    }
}
