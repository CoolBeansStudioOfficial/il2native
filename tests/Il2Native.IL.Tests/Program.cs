// The IL front end's tests: the type system (NativeAOT's, for wasm32), the importer's IL shapes, and end-to-end
// programs compiled from IL through the existing back end and run under host/run.mjs, with .NET as the oracle.
// usage: dotnet run --project tests/Il2Native.IL.Tests [-- filter]
using Il2Native.IL.Tests;

// (a crash reports and exits instead of opening Windows' error dialog on the owner's desk: an unhandled exception
// exits with 70, and the error mode, which child processes inherit, turns off the hard-error and fault boxes)
AppDomain.CurrentDomain.UnhandledException += (_, e) => { Console.Error.WriteLine($"unhandled: {e.ExceptionObject}"); Environment.Exit(70); };
if (OperatingSystem.IsWindows()) NoDialogs.SetErrorMode(0x8003);
Il2Native.IL.Lower.IlCompiler.DefaultBackEnd = new Il2Native.Wasm.WasmTarget();

if (args.Length == 3 && args[0] == "compile")
{
    // (a program by name to a module, for debugging: compile 03_objects out.wasm)
    File.WriteAllBytes(args[2], EndToEnd.Compile(args[1], File.ReadAllText(Build.Here("Programs/" + args[1] + ".cs"))));
    return 0;
}
if (args.Length == 4 && args[0] == "framework")
{
    // (a program against a framework directory, the IL CoreLib and the stock libraries: framework <dir> <program.cs> out.wasm)
    // (ME-P: with IL2NATIVE_IL_PHASES the host's own steps are marked, and each thread's CPU goes under Windows' name for the thread)
    if (OperatingSystem.IsWindows()) { Il2Native.IL.Lower.PhaseLog.ThreadName = NoDialogs.ThreadName; Il2Native.IL.Lower.PhaseLog.MainThread = (int)NoDialogs.GetCurrentThreadId(); }
    Il2Native.IL.Lower.PhaseLog.Mark("host: start");
    var dir = args[1];
    var refs = Directory.GetFiles(dir, "*.dll");
    var dll = Build.Compile(Path.GetFileNameWithoutExtension(args[2]), [File.ReadAllText(args[2])], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(dir, "System.Private.CoreLib.dll")).ToArray());
    Il2Native.IL.Lower.PhaseLog.Mark("host: C# to IL");
    var ctx = new Il2Native.IL.Types.IlContext();
    ctx.AddAssemblies(refs.Append(dll));
    ctx.SetCoreLib();
    var entry = ctx.Load(Path.GetFileNameWithoutExtension(args[2])).EntryPoint!;
    var comp = new Il2Native.IL.Lower.IlCompiler(ctx) { Checked = Environment.GetEnvironmentVariable("IL2NATIVE_IL_CHECKED") == "1" };
    if (File.Exists(Path.Combine(dir, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(dir, "il2native.natives.txt"));
    Il2Native.IL.Lower.PhaseLog.Mark("host: metadata");
    File.WriteAllBytes(args[3], comp.Compile(entry));
    Il2Native.IL.Lower.PhaseLog.Mark("host: write");
    foreach (var w in comp.Warnings.Distinct().OrderBy(w => w)) Console.Error.WriteLine("warning: " + w);
    return 0;
}
// (one program compiled as the runner's `cache` mode (CacheMode.cs) compiles it, the child of IL2NATIVE_CACHE_PROC=1: cache-one <name> out.wasm)
if (args.Length == 3 && args[0] == "cache-one") return CacheRunner.One(args[1], args[2]);
if (args.Length == 2 && args[0] == "preinit-scan")
{
    // (every static constructor of the framework's CoreLib and libraries interpreted, no module made: the outcome of each)
    var fdir = args[1];
    var frefs = Directory.GetFiles(fdir, "*.dll");
    var fctx = new Il2Native.IL.Types.IlContext();
    fctx.AddAssemblies(frefs);
    fctx.SetCoreLib();
    foreach (var line in Il2Native.IL.Lower.IlCompiler.PreinitScan(fctx, (Internal.TypeSystem.Ecma.EcmaModule)fctx.SystemModule)) Console.WriteLine(line);
    return 0;
}
// (the parallel runner's worker, tools/il-tests.mjs: jobs one per line on stdin, each run in this process and its
// output ended by a line "\u0001end <passed> <failed> <ms>"; Worker below)
if (args.Length is 1 or 2 && args[0] == "worker") return Worker.Loop(args.Length == 2 ? new StreamReader(args[1]) : Console.In);   // (worker <file>: the jobs from a file, to profile)
var filter = args.Length > 0 ? args[0] : "";
var c = new Checks(filter);
try
{
    // (IL2NATIVE_SHARD=i/n: the programs whose name falls in shard i of n; the checks that are no program run in shard 0 only)
    // (the checks that are no program, in Worker.Groups' order: those before the programs, then the programs, then the rest)
    if (Checks.FirstShard) foreach (var g in Worker.Groups) if (!g.AfterPrograms && g.Filters.Any(c.Wants)) g.Run(c);
    if (c.Wants("e2e")) EndToEnd.Run(c);
    if (c.Wants("fw")) EndToEnd.RunFramework(c);
    if (Checks.FirstShard) foreach (var g in Worker.Groups) if (g.AfterPrograms && g.Filters.Any(c.Wants)) g.Run(c);
    if (filter == "cycles") EndToEnd.RunCycles(c);   // (only by name; CI runs it in its own job)
    // (only by name, "threads" or a program's "tNNN"; CI runs it in its own job)
    if (filter == "threads" || filter.Length > 1 && filter[0] == 't' && char.IsDigit(filter[1])) EndToEnd.RunThreads(c, filter == "threads" ? "" : filter);
    if (RuntimePrograms.Wants(filter) && Checks.FirstShard) RuntimePrograms.Run(c, filter);
    // (only by name: "cache [prefix]", every program compiled in each mode (plain, serial, parallel) and the modules compared, CacheMode.cs)
    if (filter == "cache") CacheRunner.Run(c, args.Length > 1 ? args[1] : "");
}
// (IL2NATIVE_TEST_KEEP=1: the modules and assemblies stay, to compare two builds' bytes)
finally { if (Environment.GetEnvironmentVariable("IL2NATIVE_TEST_KEEP") != "1") try { Directory.Delete(Build.Dir, true); } catch { } }
Console.WriteLine($"{c.Passed} passed, {c.Failed} failed");
return c.Failed == 0 ? 0 : 1;

sealed class Checks(string filter)
{
    public int Passed, Failed;
    string _section = "";
    public bool Wants(string group) => filter.Length == 0 || group.Contains(filter) || filter.Contains(group) || group == "e2e" && char.IsDigit(filter[0]) || group == "fw" && filter.StartsWith("f");
    /// <summary>A program by name: all, or those the filter (a number prefix: "03") names.</summary>
    public bool WantsProgram(string name) => InShard(name) && (filter.Length == 0 || filter is "e2e" or "fw" || name.StartsWith(filter));
    static readonly (int I, int N) s_shard = Environment.GetEnvironmentVariable("IL2NATIVE_SHARD") is { } sh && sh.Split('/') is [var i, var n] ? (int.Parse(i), int.Parse(n)) : (0, 1);
    public static bool FirstShard => s_shard.I == 0;
    /// <summary>IL2NATIVE_SHARD=i/n: a program is in shard (a stable hash of its name) mod n.</summary>
    public static bool InShard(string name) { uint h = 2166136261; foreach (char ch in name) h = (h ^ ch) * 16777619; return h % (uint)s_shard.N == (uint)s_shard.I; }
    public void Section(string s) { _section = s; Console.WriteLine("== " + s); }
    public void Info(string s) => Console.WriteLine("   " + s);
    public void True(string what, bool ok) => Report(what, ok, "");
    public void Eq<T>(string what, T actual, T expected) => Report(what, EqualityComparer<T>.Default.Equals(actual, expected), $" (got {actual}, expected {expected})");
    void Report(string what, bool ok, string detail)
    {
        if (ok) { Passed++; Console.WriteLine("   ok   " + what); }
        else { Failed++; Console.WriteLine("   FAIL " + what + detail + "   [" + _section + "]"); }
    }
}

static partial class NoDialogs
{
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] internal static partial uint SetErrorMode(uint mode);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial nint OpenThread(uint access, int inherit, uint id);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial int CloseHandle(nint h);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial int GetThreadDescription(nint thread, out nint text);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial nint LocalFree(nint p);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] internal static partial uint GetCurrentThreadId();

    /// <summary>Windows' description of a thread of this process (the runtime names its own: ".NET Server GC", ".NET TP Worker",
    /// ".NET Tiered Compilation Worker"), or null.</summary>
    internal static string? ThreadName(int id)
    {
        nint h = OpenThread(0x0800, 0, (uint)id);   // (THREAD_QUERY_LIMITED_INFORMATION)
        if (h == 0) return null;
        try
        {
            if (GetThreadDescription(h, out nint text) < 0 || text == 0) return null;
            var s = System.Runtime.InteropServices.Marshal.PtrToStringUni(text);
            LocalFree(text);
            return s;
        }
        finally { CloseHandle(h); }
    }
}

/// <summary>The worker of the parallel runner (tools/il-tests.mjs): one job per line on stdin, run in this process one after
/// another, as the serial run runs them (the compiler's statics and the environment that a program's comments flip are
/// restored by the program that flips them). A job:
///   prog Programs|FrameworkPrograms|CyclePrograms|ThreadPrograms name   one program, as the serial run runs it
///   group name                                                            one group of checks that are no program
///   rt name                                                               one of RuntimePrograms (both builds), or r00 (the exports)
/// Its output (stderr too) ends with "\u0001end passed failed ms peak-MB" (the process's peak working set so far, and its compiles'
/// largest, AotCompiler); every 2 s a line "\u0001mem MB" (its working set and its running compile's) comes between, and at each step of
/// a program a line "\u0001step name". The process's build is its environment's (IL2NATIVE_IL_CHECKED). A line "threads N" before a
/// job: the compiler's workers in each compile of the jobs that follow (AotCompiler.Threads; the runner's --threads); no output.</summary>
static class Worker
{
    /// <summary>A group of checks that are no program: its name (the worker's "group name"), the filters that ask for it in the
    /// serial run (Checks.Wants), whether the serial run runs it after the programs, and what it runs.</summary>
    public sealed record Group(string Name, string[] Filters, bool AfterPrograms, Action<Checks> Run);
    static Group G(string name, Action<Checks> run, params string[] filters) => new(name, filters.Length > 0 ? filters : [name], false, run);
    static Group Late(string name, Action<Checks> run) => new(name, [name], true, run);

    /// <summary>Every group of checks that are no program, as the serial run's default (no filter) runs them, in its order: the
    /// serial run and the parallel runner's list alike (a new group added here is run by both).</summary>
    public static readonly Group[] Groups =
    [
        G("types", TypeSystemChecks.Run), G("import", ImporterChecks.Run), G("solver", SolverChecks.Run), G("borrows", BorrowChecks.Run),
        G("sigs", SignatureChecks.Run), G("groups", GroupChecks.Run), G("dataflow", DataflowChecks.Run), G("localgroups", LocalGroupChecks.Run, "groups"),
        G("split", SplitChecks.Run), G("holder", HolderChecks.Run),
        G("idswitch", IdSwitchChecks.Run, "solver", "idswitch"),   // (with the solver checks: shard 0)
        G("dataflow-values", ValuesDataflowChecks.Run), G("dataflow-idioms", IdiomDataflowChecks.Run), G("linq", LinqChecks.Run),
        G("needs", NeedsChecks.Run), G("reflect", ReflectChecks.Run), G("trimming", TrimWarningChecks.Run), G("sections", ModuleSectionChecks.Run),
        G("lowbackend", LowBackEndChecks.Run), G("lowpasses", LowPassesChecks.Run), G("lowmem", LowMemChecks.Run), G("lowchecks", LowChecksChecks.Run), G("lowfold", LowFoldChecks.Run),
        Late("determinism", DeterminismChecks.Run),   // (SPEC 8: against the real CoreLib)
        Late("platform", PlatformChecks.Run),   // (SPEC 2: against the real framework)
        Late("size", SizeChecks.Run),   // (SPEC 11.1.5: hello world under NetWasm's, against the real framework)
        Late("speedswitches", SpeedSwitchChecks.Run),   // (the speed rules: the same module with each off)
        Late("plugins", c => { PluginChecks.Run(c); PluginFeatureChecks.Run(c); }),
    ];
    static readonly Dictionary<string, Action<Checks>> s_groups = Groups.ToDictionary(g => g.Name, g => g.Run);

    public static int Loop(TextReader jobs)
    {
        Console.SetError(Console.Out);
        // (a compile, a node run or ilasm still going when the runner ends this worker (a job over its time limit) ends with it)
        ChildrenEndWithWorker.Arm();
        // (the process's working set every 2 s, "\u0001mem MB", so that the runner knows what a running job has taken already)
        // (to the process's own stdout, never to Console.Out: the in-process oracle redirects that while .NET runs a program)
        var stdout = Console.Out;
        using var memTimer = new System.Threading.Timer(_ => stdout.WriteLine($"\u0001mem {(Environment.WorkingSet + AotCompiler.CurrentWorkingSet()) >> 20}"), null, 2000, 2000);
        // (each step of a program as it starts, "\u0001step name": what a job that times out was doing, the runner's record of it)
        EndToEnd.Step = s => stdout.WriteLine($"\u0001step {s}");
        string? line;
        while ((line = jobs.ReadLine()) != null)
        {
            if (line.Length == 0) continue;
            if (line.StartsWith("threads ", StringComparison.Ordinal)) { AotCompiler.Threads = int.Parse(line[8..].Trim()); continue; }
            if (line == "list-groups") { Console.WriteLine(string.Join(" ", Groups.Select(g => g.Name)) + "\u0001end 0 0 0"); continue; }
            var w = line.Split(' ');
            var c = new Checks("");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            // (what the job spent: the process's CPU (every thread's), the GC's pauses, the C# compiles and node runs, JobStats)
            var self = System.Diagnostics.Process.GetCurrentProcess();
            var cpu0 = self.TotalProcessorTime; var pause0 = GC.GetTotalPauseDuration(); int gen0 = GC.CollectionCount(0), gen2 = GC.CollectionCount(2);
            JobStats.Reset();
            try
            {
                switch (w[0])
                {
                    case "prog" when w[1] == "Programs": EndToEnd.RunStubProgram(c, Build.Here("Programs/" + w[2] + ".cs")); break;
                    case "prog":
                        var fw = EndToEnd.FrameworkDir() ?? throw new Exception("no framework (node tools/build-corelib.mjs, or IL2NATIVE_FRAMEWORK)");
                        EndToEnd.RunProgram(c, fw, Build.Here(w[1] + "/" + w[2] + (File.Exists(Build.Here(w[1] + "/" + w[2] + ".il")) ? ".il" : ".cs")), programTypes: w[1] != "FrameworkPrograms");
                        break;
                    case "group": s_groups[w[1]](c); break;
                    case "rt": RuntimePrograms.Run(c, w[1]); break;
                    default: throw new Exception("unknown job: " + line);
                }
            }
            catch (Exception e) { c.True($"{line}: ran without an exception ({e.GetType().Name}: {e.Message})", false); Console.WriteLine(e.StackTrace); }
            long jobMs = clock.ElapsedMilliseconds;
            self.Refresh();
            var cpuJob = self.TotalProcessorTime - cpu0; var pauseJob = GC.GetTotalPauseDuration() - pause0;
            int g0 = GC.CollectionCount(0) - gen0, g2 = GC.CollectionCount(2) - gen2;
            var gcClock = System.Diagnostics.Stopwatch.StartNew();
            // (the job's garbage handed back to the system, so that an idle worker holds little: the runner budgets by free memory)
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            // (stat: job wall, CPU, GC pauses, gen0 and gen2 collections, the forced collection after it, C# compiles ms and count, node runs ms
            // and count, the compiler's processes ms, count and CPU ms, the in-process compiles for the compiler's state ms and count)
            Console.WriteLine($"\u0001stat {jobMs} {(long)cpuJob.TotalMilliseconds} {(long)pauseJob.TotalMilliseconds} {g0} {g2} {gcClock.ElapsedMilliseconds} {JobStats.Ms(JobStats.CSharpTicks)} {JobStats.CSharpCount} {JobStats.Ms(JobStats.NodeTicks)} {JobStats.NodeCount}"
                + $" {JobStats.Ms(JobStats.CompilerTicks)} {JobStats.CompilerCount} {JobStats.CompilerCpuMs} {JobStats.Ms(JobStats.StateTicks)} {JobStats.StateCount}");
            if (EndToEnd.Times != default) Console.WriteLine($"\u0001time {EndToEnd.Times.Oracle} {EndToEnd.Times.Compile} {EndToEnd.Times.Run}");
            EndToEnd.Times = default;
            Console.Out.Flush();
            Console.WriteLine($"\u0001end {c.Passed} {c.Failed} {clock.ElapsedMilliseconds} {(System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 + AotCompiler.PeakWorkingSet) >> 20}");
            Console.Out.Flush();
        }
        if (Environment.GetEnvironmentVariable("IL2NATIVE_TEST_KEEP") != "1") try { Directory.Delete(Build.Dir, true); } catch { }
        return 0;
    }
}

