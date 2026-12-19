using Internal.TypeSystem;
using Il2Native.IL.Cache;
using Il2Native.IL.Lower;
using Il2Native.IL.Types;

namespace Il2Native.IL.Tests;

/// <summary>Group `parallel`, tests 540-549: the import executor's
/// contract, and import's thread safety on real programs: every method hello and the bench reach imported again serially
/// and through the parallel executor gives the same body, import facts and summary (Cache/ImportHarness.cs).</summary>
static class ParallelChecks
{
    public static void Run(Checks c)
    {
        c.Section("parallel: the import executor (540)");
        Executor(c);
        var fw = EndToEnd.FrameworkDir();
        if (fw == null) { c.Info("no framework (node tools/build-corelib.mjs): 541-547 skipped"); return; }
        WaveChecks.Run(c, fw);
        int workers = Math.Max(2, ParallelImportExecutor.Workers() is > 1 and var w ? w : Math.Min(Environment.ProcessorCount, 16));
        c.Section("parallel: hello's imports, serial vs parallel (541)");
        Imports(c, fw, "p541_hello", File.ReadAllText(Path.Combine(EndToEnd.RepoRoot, "tools", "hello42.cs")), workers, "p543");
        if (Environment.GetEnvironmentVariable("IL2NATIVE_PARALLEL_BENCH") != "0")
        {
            c.Section("parallel: the bench's imports, serial vs parallel (542)");
            var bench = File.ReadAllText(Path.Combine(EndToEnd.RepoRoot, "tools", "bench", "Programs.cs"))
                + "\nstatic class IlMain { static void Main() => Bench.RunAll(); }\n";
            Imports(c, fw, "p542_bench", bench, workers, "p544");
        }
    }

    static void Executor(Checks c)
    {
        using var ex = new ParallelImportExecutor(4) { ParallelFrom = 1 };
        // every item runs exactly once
        var hits = new int[1000];
        ex.Run(Enumerable.Range(0, 1000).ToArray(), i => Interlocked.Increment(ref hits[i]));
        c.True("540a every item of a batch runs once", hits.All(h => h == 1));
        // the earliest failing item's exception, as the serial loop meets it
        var items = Enumerable.Range(0, 200).ToArray();
        Exception? got = null;
        try { ex.Run(items, i => { if (i == 150) throw new InvalidOperationException("late"); if (i == 37) { Thread.Sleep(20); throw new ArgumentException("first"); } }); }
        catch (Exception e) { got = e; }
        c.True("540b the earliest item's exception is rethrown", got is ArgumentException { Message: "first" });
        // the executor is reusable after a failure, and an empty batch is nothing
        int n = 0;
        ex.Run(items, _ => Interlocked.Increment(ref n));
        ex.Run(Array.Empty<int>(), _ => throw new Exception());
        c.Eq("540c the next batch after a failure runs whole", n, 200);
        // work runs on several threads
        var threads = new System.Collections.Concurrent.ConcurrentDictionary<int, bool>();
        ex.Run(Enumerable.Range(0, 64).ToArray(), _ => { threads[Environment.CurrentManagedThreadId] = true; Thread.Sleep(5); });
        c.True("540d a batch runs on more than one thread", threads.Count > 1);
        // the serial executor stops at the first failure
        int ran = 0;
        try { SerialImportExecutor.Instance.Run(items, i => { ran++; if (i == 3) throw new Exception(); }); } catch { }
        c.Eq("540e the serial executor stops at the first failure", ran, 4);
        // the switch: unset and 0 serial, 1 one per core, n that many
        c.True("540f IL2NATIVE_PARALLEL: unset/0 serial, 1 the cores, n that many", ParallelImportExecutor.Workers(null) == 0 && ParallelImportExecutor.Workers("0") == 0
            && ParallelImportExecutor.Workers("1") == Math.Min(Environment.ProcessorCount, 16) && ParallelImportExecutor.Workers("3") == 3 && ParallelImportExecutor.For(0) is SerialImportExecutor);
    }

    static void Imports(Checks c, string fw, string name, string source, int workers, string coldId)
    {
        var refs = Directory.GetFiles(fw, "*.dll");
        var dll = Build.Compile(name, [source], refs.Where(r => !Path.GetFileName(r).StartsWith("System.Private.CoreLib")).Append(Path.Combine(fw, "System.Private.CoreLib.dll")).ToArray());
        IlCompiler Fresh(out IlContext ctx)
        {
            ctx = new IlContext(TestConfiguration.Browser32);
            ctx.AddAssemblies(refs.Append(dll));
            ctx.SetCoreLib();
            var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget(), checkedBuild: Environment.GetEnvironmentVariable("IL2NATIVE_IL_CHECKED") == "1");
            if (File.Exists(Path.Combine(fw, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw, "il2native.natives.txt"));
            return comp;
        }
        var comp = Fresh(out var ctx);
        int repeats = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_PARALLEL_REPEATS"), out int r) ? r : 2;
        MethodDesc[]? lowered = null;
        var res = ImportHarness.Check(() => comp.Compile(ctx.Load(name).EntryPoint!), workers, repeats, m => lowered = m);
        c.Info($"{res.Methods} methods; serial {res.SerialMs:F0} ms, {res.Workers} workers {res.ParallelMs:F0} ms (best of {repeats}): x{res.SerialMs / Math.Max(1, res.ParallelMs):F2}");
        foreach (var d in res.Differences.Take(10)) c.Info("differs: " + d);
        c.Eq($"{name[..4]} every import the same serially and in parallel, after the compile ({repeats} parallel runs)", res.Differences.Count, 0);
        // the cold pass: two fresh compilers, one imported in parallel first, the other serially
        var (cold, skipped) = ImportHarness.CheckCold(lowered!, () => Fresh(out _), workers);
        c.Info($"cold: {cold.Methods} methods ({skipped} compiler-made skipped); serial {cold.SerialMs:F0} ms, {cold.Workers} workers {cold.ParallelMs:F0} ms: x{cold.SerialMs / Math.Max(1, cold.ParallelMs):F2}; longest import {cold.Longest}");
        foreach (var d in cold.Differences.Take(10)) c.Info("differs: " + d);
        c.Eq($"{coldId} cold: every import the same serially and in parallel in fresh type systems", cold.Differences.Count, 0);
    }
}
