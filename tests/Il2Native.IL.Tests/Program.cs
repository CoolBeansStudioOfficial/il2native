// The IL front end's tests: the type system (NativeAOT's, for wasm32), the importer's IL shapes, and end-to-end
// programs compiled from IL through the existing back end and run under host/run.mjs, with .NET as the oracle.
// usage: dotnet run --project tests/Il2Native.IL.Tests [-- filter]
using Il2Native.IL.Tests;

// (a crash reports and exits instead of opening Windows' error dialog on the owner's desk: an unhandled exception
// exits with 70, and the error mode, which child processes inherit, turns off the hard-error and fault boxes)
AppDomain.CurrentDomain.UnhandledException += (_, e) => { Console.Error.WriteLine($"unhandled: {e.ExceptionObject}"); Environment.Exit(70); };
if (OperatingSystem.IsWindows()) NoDialogs.SetErrorMode(0x8003);

if (args.Length == 3 && args[0] == "compile")
{
    // (a program by name to a module, for debugging: compile 03_objects out.wasm)
    File.WriteAllBytes(args[2], EndToEnd.Compile(args[1], File.ReadAllText(Build.Here("Programs/" + args[1] + ".cs"))));
    return 0;
}
if (args.Length == 4 && args[0] == "framework")
{
    // (a program against a framework directory, the IL CoreLib and the stock libraries: framework <dir> <program.cs> out.wasm)
    var dir = args[1];
    var refs = Directory.GetFiles(dir, "*.dll");
    var dll = Build.Compile(Path.GetFileNameWithoutExtension(args[2]), [File.ReadAllText(args[2])], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(dir, "System.Private.CoreLib.dll")).ToArray());
    var ctx = new Il2Native.IL.Types.IlContext();
    ctx.AddAssemblies(refs.Append(dll));
    ctx.SetCoreLib();
    var entry = ctx.Load(Path.GetFileNameWithoutExtension(args[2])).EntryPoint!;
    var comp = new Il2Native.IL.Lower.IlCompiler(ctx) { Checked = Environment.GetEnvironmentVariable("IL2NATIVE_IL_CHECKED") == "1" };
    if (File.Exists(Path.Combine(dir, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(dir, "il2native.natives.txt"));
    File.WriteAllBytes(args[3], comp.Compile(entry));
    foreach (var w in comp.Warnings.Distinct().OrderBy(w => w)) Console.Error.WriteLine("warning: " + w);
    return 0;
}
// (one program compiled as the cache mode (CacheMode.cs) compiles it, the child of IL2NATIVE_CACHE_PROC=1: cache-one <name> out.wasm)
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
    if (Checks.FirstShard)
    {
        if (c.Wants("types")) TypeSystemChecks.Run(c);
        if (c.Wants("import")) ImporterChecks.Run(c);
        if (c.Wants("solver")) SolverChecks.Run(c);
        if (c.Wants("borrows")) BorrowChecks.Run(c);
        if (c.Wants("sigs")) SignatureChecks.Run(c);
        if (c.Wants("groups")) GroupChecks.Run(c);
        if (c.Wants("dataflow")) DataflowChecks.Run(c);
        if (c.Wants("groups")) LocalGroupChecks.Run(c);
        if (c.Wants("split")) SplitChecks.Run(c);
        if (c.Wants("holder")) HolderChecks.Run(c);
        if (c.Wants("solver") || c.Wants("idswitch")) IdSwitchChecks.Run(c);   // (with the solver checks: shard 0)
        if (c.Wants("dataflow-values")) ValuesDataflowChecks.Run(c);
        if (c.Wants("dataflow-idioms")) IdiomDataflowChecks.Run(c);
        if (c.Wants("linq")) LinqChecks.Run(c);
        if (c.Wants("needs")) NeedsChecks.Run(c);
        if (c.Wants("reflect")) ReflectChecks.Run(c);
        if (c.Wants("trimming")) TrimWarningChecks.Run(c);
        if (c.Wants("sections")) ModuleSectionChecks.Run(c);
        if (c.Wants("importcache") && Checks.FirstShard) ImportCacheChecks.Run(c);
        if (c.Wants("cachechecks")) CacheChecks.Run(c);
    }
    if (c.Wants("e2e")) EndToEnd.Run(c);
    if (c.Wants("fw")) EndToEnd.RunFramework(c);
    if (c.Wants("determinism") && Checks.FirstShard) DeterminismChecks.Run(c);   // (SPEC 8: against the real CoreLib)
    if (c.Wants("plugins") && Checks.FirstShard) { PluginChecks.Run(c); PluginFeatureChecks.Run(c); }
    if (filter == "parallel" && Checks.FirstShard) ParallelChecks.Run(c);   // (only by name: tests 540-549)
    if (filter == "cycles") EndToEnd.RunCycles(c);   // (only by name; CI runs it in its own job)
    // (only by name, "threads" or a program's "tNNN"; CI runs it in its own job)
    if (filter == "threads" || filter.Length > 1 && filter[0] == 't' && char.IsDigit(filter[1])) EndToEnd.RunThreads(c, filter == "threads" ? "" : filter);
    if (RuntimePrograms.Wants(filter) && Checks.FirstShard) RuntimePrograms.Run(c, filter);
    // (only by name: "cache [prefix]", every program compiled in each cache mode and the modules compared, CacheMode.cs)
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
}

/// <summary>The worker of the parallel runner (tools/il-tests.mjs): one job per line on stdin, run in this process one after
/// another, as the serial run runs them (the compiler's statics and the environment that a program's comments flip are
/// restored by the program that flips them). A job:
///   prog Programs|FrameworkPrograms|CyclePrograms|ThreadPrograms name   one program, as the serial run runs it
///   group name                                                            one group of checks that are no program
///   rt name                                                               one of RuntimePrograms (both builds), or r00 (the exports)
/// Its output (stderr too) ends with "\u0001end passed failed ms peak-MB" (the process's peak working set so far); every 2 s
/// a line "\u0001mem MB" (its working set) comes between. The process's build is its environment's (IL2NATIVE_IL_CHECKED).</summary>
static class Worker
{
    static readonly Dictionary<string, Action<Checks>> s_groups = new()
    {
        ["types"] = TypeSystemChecks.Run, ["import"] = ImporterChecks.Run, ["solver"] = SolverChecks.Run, ["borrows"] = BorrowChecks.Run,
        ["sigs"] = SignatureChecks.Run, ["groups"] = GroupChecks.Run, ["dataflow"] = DataflowChecks.Run, ["localgroups"] = LocalGroupChecks.Run,
        ["split"] = SplitChecks.Run, ["holder"] = HolderChecks.Run, ["idswitch"] = IdSwitchChecks.Run, ["dataflow-values"] = ValuesDataflowChecks.Run,
        ["dataflow-idioms"] = IdiomDataflowChecks.Run, ["linq"] = LinqChecks.Run, ["needs"] = NeedsChecks.Run, ["reflect"] = ReflectChecks.Run,
        ["importcache"] = ImportCacheChecks.Run, ["cachechecks"] = CacheChecks.Run,
        ["plugins"] = c => { PluginChecks.Run(c); PluginFeatureChecks.Run(c); },
    };

    /// <summary>The groups the serial run's default (no filter) runs, in its order: the runner's list.</summary>
    public static IEnumerable<string> Groups => s_groups.Keys;

    public static int Loop(TextReader jobs)
    {
        Console.SetError(Console.Out);
        // (the process's working set every 2 s, "\u0001mem MB", so that the runner knows what a running job has taken already)
        using var memTimer = new System.Threading.Timer(_ => Console.WriteLine($"\u0001mem {Environment.WorkingSet >> 20}"), null, 2000, 2000);
        string? line;
        while ((line = jobs.ReadLine()) != null)
        {
            if (line.Length == 0) continue;
            if (line == "list-groups") { Console.WriteLine(string.Join(" ", s_groups.Keys) + "\u0001end 0 0 0"); continue; }
            var w = line.Split(' ');
            var c = new Checks("");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                switch (w[0])
                {
                    case "prog" when w[1] == "Programs": EndToEnd.RunStubProgram(c, Build.Here("Programs/" + w[2] + ".cs")); break;
                    case "prog":
                        var fw = EndToEnd.FrameworkDir() ?? throw new Exception("no framework (node tools/build-corelib.mjs, or IL2NATIVE_FRAMEWORK)");
                        EndToEnd.RunProgram(c, fw, Build.Here(w[1] + "/" + w[2] + ".cs"), programTypes: w[1] != "FrameworkPrograms");
                        break;
                    case "group": s_groups[w[1]](c); break;
                    case "rt": RuntimePrograms.Run(c, w[1]); break;
                    default: throw new Exception("unknown job: " + line);
                }
            }
            catch (Exception e) { c.True($"{line}: ran without an exception ({e.GetType().Name}: {e.Message})", false); Console.WriteLine(e.StackTrace); }
            // (the job's garbage handed back to the system, so that an idle worker holds little: the runner budgets by free memory)
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            if (EndToEnd.Times != default) Console.WriteLine($"\u0001time {EndToEnd.Times.Oracle} {EndToEnd.Times.Compile} {EndToEnd.Times.Run}");
            EndToEnd.Times = default;
            Console.Out.Flush();
            Console.WriteLine($"\u0001end {c.Passed} {c.Failed} {clock.ElapsedMilliseconds} {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 >> 20}");
            Console.Out.Flush();
        }
        if (Environment.GetEnvironmentVariable("IL2NATIVE_TEST_KEEP") != "1") try { Directory.Delete(Build.Dir, true); } catch { }
        return 0;
    }
}

