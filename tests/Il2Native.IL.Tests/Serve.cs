using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Il2Native.IL.Tests;

/// <summary>Where a test's time goes, by phase of the harness (tools/test.mjs sums them over the suite): the oracle's Roslyn
/// compile and its run, the program's Roslyn compile, the compiler (load: the IlContext over the framework's assemblies;
/// compile: IlCompiler.Compile), and the module's run under node. Single-threaded, as the runner is.</summary>
static class Phases
{
    public static readonly Dictionary<string, long> Ms = new();
    public static void Reset() => Ms.Clear();
    public static T Time<T>(string phase, Func<T> f)
    {
        var sw = Stopwatch.StartNew();
        try { return f(); }
        finally { Ms[phase] = Ms.GetValueOrDefault(phase) + sw.ElapsedMilliseconds; }
    }
    public static void Time(string phase, Action f) => Time(phase, () => { f(); return 0; });
}

/// <summary>IL2NATIVE_TEST_CACHE=dir: what the harness makes that does not depend on the compiler under test, kept by content
/// hash across runs. Roslyn's assemblies (deterministic: the same sources and references give the same bytes, so a hit is the
/// assembly a fresh compile would make) and the .NET oracle's output (keyed by the program's name and source and the
/// running .NET's exact version). Off without the variable; IL2NATIVE_TEST_CACHE_ORACLE=0 turns the oracle's part off.</summary>
static class TestCache
{
    public static readonly string? Dir = Environment.GetEnvironmentVariable("IL2NATIVE_TEST_CACHE") is { Length: > 0 } d ? d : null;
    static readonly bool s_oracle = Environment.GetEnvironmentVariable("IL2NATIVE_TEST_CACHE_ORACLE") != "0";
    public static int Hits, Misses;
    static readonly Dictionary<string, string> s_fileHashes = new(StringComparer.Ordinal);

    static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32];

    /// <summary>A reference's content hash, once per process per path (with its length and time, so a rebuilt file is hashed again).</summary>
    static string FileHash(string path)
    {
        var fi = new FileInfo(path);
        var k = path + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
        if (s_fileHashes.TryGetValue(k, out var h)) return h;
        using var fs = File.OpenRead(path);
        return s_fileHashes[k] = Convert.ToHexString(SHA256.HashData(fs))[..32];
    }

    static readonly string s_roslyn = typeof(Microsoft.CodeAnalysis.CSharp.CSharpCompilation).Assembly.GetName().Version + "|" +
        System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(Microsoft.CodeAnalysis.CSharp.CSharpCompilation).Assembly)?.InformationalVersion;

    /// <summary>Roslyn's assembly for these inputs: copied from the cache into dir (dll and pdb) and true, or false (the caller
    /// compiles, then Store).</summary>
    public static bool TryAssembly(string key, string dll, string pdb)
    {
        if (Dir == null) return false;
        var src = Path.Combine(Dir, "roslyn", key);
        if (!File.Exists(src + ".dll") || !File.Exists(src + ".pdb")) { Misses++; return false; }
        File.Copy(src + ".dll", dll, true);
        File.Copy(src + ".pdb", pdb, true);
        Hits++;
        return true;
    }

    public static string AssemblyKey(string name, string[] sources, string[] references, string options) =>
        Dir == null ? "" : Hash("roslyn-v1\n" + s_roslyn + "\n" + name + "\n" + options + "\n" + string.Join("\n", references.Select(r => Path.GetFileName(r) + "=" + FileHash(r))) + "\n" + string.Join("\n\u0000", sources));

    public static void StoreAssembly(string key, string dll, string pdb)
    {
        if (Dir == null) return;
        var dst = Path.Combine(Dir, "roslyn", key);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        Put(dll, dst + ".dll"); Put(pdb, dst + ".pdb");
    }

    /// <summary>A file put by a rename, so a reader in another worker never sees half of it.</summary>
    static void Put(string from, string to)
    {
        var tmp = to + "." + Environment.ProcessId + ".tmp";
        File.Copy(from, tmp, true);
        try { File.Move(tmp, to, true); } catch { try { File.Delete(tmp); } catch { } }
    }

    /// <summary>The oracle's output by content: produce runs on a miss. A program that talks to the test server is never cached.</summary>
    public static string Oracle(string kind, string name, string[] sources, Func<string> produce)
    {
        if (Dir == null || !s_oracle || sources.Any(s => s.Contains("IL2NATIVE_TEST_SERVER", StringComparison.Ordinal))) return produce();
        var file = Path.Combine(Dir, "oracle", Hash("oracle-v1\n" + kind + "\n" + Environment.Version + "\n" + name + "\n" + string.Join("\n\u0000", sources)) + ".txt");
        if (File.Exists(file)) { Hits++; return File.ReadAllText(file, Encoding.UTF8); }
        Misses++;
        var r = produce();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, r, new UTF8Encoding(false));
        try { File.Move(tmp, file, true); } catch { try { File.Delete(tmp); } catch { } }
        return r;
    }
}

/// <summary>`serve`: the worker of tools/test.mjs. One process runs many tests, one at a time, so the compiler's JIT, Roslyn's
/// warm-up and the harness's caches are paid once per worker, not once per program. Each stdin line names a job (`list` prints
/// them all); its output goes to stdout as a plain run's would (stderr joined to it), then one line
/// "\u0001END {json}" with its passes, failures and phase times. The jobs run as the plain runner runs them: the same
/// methods, in the same process, with the same environment.</summary>
static class Serve
{
    /// <summary>The checks that are no program, by group, as Program.cs runs them in shard 0.</summary>
    static readonly (string Name, Action<Checks> Run)[] s_checks =
    [
        ("types", TypeSystemChecks.Run), ("import", ImporterChecks.Run), ("solver", SolverChecks.Run), ("borrows", BorrowChecks.Run),
        ("sigs", SignatureChecks.Run), ("groups", c => { GroupChecks.Run(c); LocalGroupChecks.Run(c); }), ("dataflow", DataflowChecks.Run),
        ("split", SplitChecks.Run), ("holder", HolderChecks.Run), ("idswitch", IdSwitchChecks.Run), ("dataflow-values", ValuesDataflowChecks.Run),
        ("dataflow-idioms", IdiomDataflowChecks.Run), ("linq", LinqChecks.Run), ("needs", NeedsChecks.Run), ("reflect", ReflectChecks.Run),
        ("importcache", ImportCacheChecks.Run), ("cachechecks", CacheChecks.Run), ("plugins", c => { PluginChecks.Run(c); PluginFeatureChecks.Run(c); }),
        ("parallel", ParallelChecks.Run),
    ];

    static IEnumerable<string> Names(string dir) =>
        Directory.GetFiles(Build.Here(dir), "*.cs").OrderBy(f => f, StringComparer.Ordinal).Select(f => Path.GetFileNameWithoutExtension(f)!);

    /// <summary>Every job, "group kind:name": group default (the plain run's), cycles, threads, parallel.</summary>
    public static IEnumerable<string> List()
    {
        foreach (var (n, _) in s_checks) yield return (n == "parallel" ? "parallel" : "default") + " check:" + n;
        foreach (var n in Names("Programs")) yield return "default e2e:" + n;
        foreach (var n in Names("FrameworkPrograms")) yield return "default fw:" + n;
        yield return "default rt:r00";
        foreach (var n in Names("RuntimePrograms")) yield return "default rt:" + n;
        foreach (var n in Names("CyclePrograms")) yield return "cycles cycles:" + n;
        foreach (var n in Names("ThreadPrograms")) yield return "threads threads:" + n;
    }

    public static int Run()
    {
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(stdout);
        Console.SetError(stdout);
        string? line;
        while ((line = Console.In.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.Length == 0) continue;
            if (line == "list") { foreach (var j in List()) stdout.WriteLine(j); stdout.WriteLine("\u0001END {}"); continue; }
            var c = new Checks("");
            Phases.Reset();
            int hits = TestCache.Hits, misses = TestCache.Misses;
            var sw = Stopwatch.StartNew();
            string? crash = null;
            try { One(c, line); }
            catch (Exception e) { crash = e.GetType().Name + ": " + e.Message.Split('\n')[0]; Console.WriteLine("   FAIL " + line + ": the job threw " + e); c.Failed++; }
            sw.Stop();
            var phases = string.Join(",", Phases.Ms.Select(kv => $"\"{kv.Key}\":{kv.Value}"));
            stdout.WriteLine($"\u0001END {{\"job\":\"{line}\",\"passed\":{c.Passed},\"failed\":{c.Failed},\"ms\":{sw.ElapsedMilliseconds},\"cacheHits\":{TestCache.Hits - hits},\"cacheMisses\":{TestCache.Misses - misses},\"peakMB\":{Process.GetCurrentProcess().PeakWorkingSet64 >> 20},\"phases\":{{{phases}}}}}");
        }
        return 0;
    }

    static void One(Checks c, string job)
    {
        var colon = job.IndexOf(':');
        var (kind, name) = (job[..colon], job[(colon + 1)..]);
        switch (kind)
        {
            case "check": s_checks.First(x => x.Name == name).Run(c); break;
            case "e2e": EndToEnd.RunOne(c, Path.Combine(Build.Here("Programs"), name + ".cs")); break;
            case "fw": EndToEnd.RunProgram(c, "FrameworkPrograms", name, programTypes: false); break;
            case "cycles": EndToEnd.RunProgram(c, "CyclePrograms", name, programTypes: true); break;
            case "threads": EndToEnd.RunProgram(c, "ThreadPrograms", name, programTypes: true); break;
            case "rt": RuntimePrograms.Run(c, name); break;
            default: throw new ArgumentException("no job kind " + kind);
        }
    }
}
