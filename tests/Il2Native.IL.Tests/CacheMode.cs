using System.Diagnostics;
using Il2Native.IL.Lower;
using Il2Native.IL.Types;

namespace Il2Native.IL.Tests;

/// <summary>The runner mode `cache`: every IL test program
/// (Programs, FrameworkPrograms, CyclePrograms, ThreadPrograms, RuntimePrograms shipped and checked, and the
/// benchmarks) compiled once per mode, and every mode's module must be byte-identical to the first mode's. Nothing is
/// run: the suites check behaviour; this checks that a cached, a verified or a parallel compile makes exactly the
/// module the plain compile makes.
///
///   Il2Native.IL.Tests cache [prefix]      (prefix: the programs whose name starts with it, "03", "f17", "t02", "r0", "bench")
///
/// The modes (IL2NATIVE_CACHE_MODES, a comma-separated list; default off,cold,warm,verify,cross,serial,parallel):
///   off       IL2NATIVE_CACHE=off: the reference
///   cold      IL2NATIVE_CACHE=on, an empty cache directory of the program's own
///   warm      IL2NATIVE_CACHE=on, the same directory, which cold filled
///   verify    IL2NATIVE_CACHE=verify, the same directory: every hit recomputed and compared (a mismatch fails the compile)
///   cross     IL2NATIVE_CACHE=on, one directory shared by every program this process compiles (IL2NATIVE_CACHE_SHARED=dir
///             shares it across processes too, the test shards writing at once): entries made by other programs, whose
///             facts differ, are hits or misses by their recorded reads
///   crossverify  IL2NATIVE_CACHE=verify on the shared directory
///   serial    IL2NATIVE_PARALLEL=0, cache off
///   parallel  IL2NATIVE_PARALLEL=$IL2NATIVE_CACHE_PARALLEL (default 1), cache off
///   name:SW=v;SW2=v  any other mode, given by its switches
/// A switch the compiler does not have yet is simply not read, so on a compiler without the cache every mode is a
/// plain compile and the mode checks that compiling a program again in one process makes the same bytes.
///
/// The switches are set in this process's environment around each compile, so the compiler must read them per compile
/// (not once into a static). IL2NATIVE_CACHE_PROC=1 compiles each (program, mode) in a child process instead
/// (`cache-one`), which needs nothing of the compiler but costs a process start each. IL2NATIVE_SHARD=i/n splits the
/// programs as the suites do. The per-mode compile times (Roslyn excluded) are summed at the end: cold against off is
/// the cost of recording and writing, warm against off the gain.</summary>
static class CacheRunner
{
    record Mode(string Name, Dictionary<string, string?> Env, string? Dir);
    record Program(string Name, string Kind, string Source, bool Checked);

    static readonly string s_root = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_TEST_DIR") is { Length: > 0 } d ? d
        : Path.Combine(Path.GetTempPath(), "il2native-cache-mode", Environment.ProcessId.ToString());

    static List<Mode> Modes()
    {
        var list = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_MODES") is { Length: > 0 } m ? m : "off,cold,warm,verify,cross,serial,parallel";
        var par = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_PARALLEL") is { Length: > 0 } p ? p : "1";
        var modes = new List<Mode>();
        foreach (var name in list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            modes.Add(name switch
            {
                "off" => new(name, new() { ["IL2NATIVE_CACHE"] = "off" }, null),
                "cold" => new(name, new() { ["IL2NATIVE_CACHE"] = "on" }, "own-fresh"),
                "warm" => new(name, new() { ["IL2NATIVE_CACHE"] = "on" }, "own"),
                "verify" => new(name, new() { ["IL2NATIVE_CACHE"] = "verify" }, "own"),
                "cross" => new(name, new() { ["IL2NATIVE_CACHE"] = "on" }, "shared"),
                "crossverify" => new(name, new() { ["IL2NATIVE_CACHE"] = "verify" }, "shared"),
                "serial" => new(name, new() { ["IL2NATIVE_CACHE"] = "off", ["IL2NATIVE_PARALLEL"] = "0" }, null),
                "parallel" => new(name, new() { ["IL2NATIVE_CACHE"] = "off", ["IL2NATIVE_PARALLEL"] = par }, null),
                _ when name.Contains(':') => new(name[..name.IndexOf(':')], name[(name.IndexOf(':') + 1)..].Split(';', StringSplitOptions.RemoveEmptyEntries).Select(kv => kv.Split('=', 2)).ToDictionary(kv => kv[0], kv => (string?)(kv.Length > 1 ? kv[1] : "")), null),
                _ => throw new ArgumentException($"IL2NATIVE_CACHE_MODES: no mode \"{name}\" (off, cold, warm, verify, cross, crossverify, serial, parallel, or name:SW=v;SW=v)"),
            });
        return modes;
    }

    static List<Program> Programs(string prefix)
    {
        var all = new List<Program>();
        void Dir(string dir, string kind)
        {
            foreach (var f in Directory.GetFiles(Build.Here(dir), "*.cs").OrderBy(f => f, StringComparer.Ordinal))
            {
                var src = File.ReadAllText(f);
                var name = Path.GetFileNameWithoutExtension(f);
                if (kind == "rt") { all.Add(new(name, kind, src, false)); all.Add(new(name + ".checked", kind, src, true)); }
                else all.Add(new(name, kind, src, EndToEnd.s_checked));
            }
        }
        Dir("Programs", "stub");
        Dir("FrameworkPrograms", "fw");
        Dir("CyclePrograms", "fw");
        Dir("ThreadPrograms", "fw");
        Dir("RuntimePrograms", "rt");
        var bench = Path.Combine(EndToEnd.RepoRoot, "tools", "bench", "Programs.cs");
        if (File.Exists(bench)) all.Add(new("bench", "fw", File.ReadAllText(bench) + "\nstatic class IlMain { static void Main() => Bench.RunAll(); }\n", EndToEnd.s_checked));
        return all.Where(p => (prefix.Length == 0 || p.Name.StartsWith(prefix, StringComparison.Ordinal)) && Checks.InShard(p.Name)).ToList();
    }

    public static void Run(Checks c, string prefix)
    {
        var modes = Modes();
        c.Section($"cache: every IL test program compiled {string.Join(", ", modes.Select(m => m.Name))}; each module byte-identical to {modes[0].Name}'s");
        var fw = EndToEnd.FrameworkDir();
        var programs = Programs(prefix);
        bool proc = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_PROC") == "1";
        var shared = Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_SHARED") is { Length: > 0 } s ? s : Path.Combine(s_root, "shared");
        c.Info($"{programs.Count} programs; cache directories under {s_root}{(proc ? "; one process per compile" : "")}; shared: {shared}");
        var total = modes.ToDictionary(m => m.Name, _ => 0L);
        int compared = 0, skipped = 0;
        (string Name, string Dll)? warmDll = null;
        // (one untimed compile first, in the first mode, so the first program's first mode does not pay the compiler's JIT
        // for every mode's time; IL2NATIVE_CACHE_WARMUP=0 skips it)
        if (!proc && Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_WARMUP") != "0" && programs.FirstOrDefault(p => p.Kind == "stub" || fw != null) is { } w)
            try { var sw = Stopwatch.StartNew(); warmDll = (w.Name, Assembly(w, fw)); WithEnv(modes[0].Env, () => Compile(w, fw, warmDll.Value.Dll)); c.Info($"warm-up: {w.Name} in {sw.ElapsedMilliseconds} ms (untimed)"); }
            catch (Exception e) { c.Info($"warm-up: {w.Name} does not compile ({e.Message.Split('\n')[0]})"); }
        foreach (var p in programs)
        {
            if (p.Kind != "stub" && fw == null) { skipped++; continue; }
            var own = Path.Combine(s_root, "own", p.Name);
            string? dll;
            try { dll = proc ? null : warmDll?.Name == p.Name ? warmDll.Value.Dll : Assembly(p, fw); }
            catch (Exception e) { c.True($"{p.Name}: compiles with Roslyn ({e.Message.Split('\n')[0]})", false); continue; }
            byte[]? reference = null;
            var times = new List<string>();
            bool allSame = true;
            foreach (var m in modes)
            {
                if (m.Dir == "own-fresh") TryDelete(own);
                var env = new Dictionary<string, string?>(m.Env);
                if (m.Dir != null) env["IL2NATIVE_CACHE_DIR"] = m.Dir == "shared" ? shared : own;
                // (the store's hits and misses, IL2NATIVE_CACHE_STATS=1: the compiler's lines that mention the cache, captured
                // from its stderr and shown under the program)
                bool stats = env.TryGetValue("IL2NATIVE_CACHE", out var cv) && cv is "on" or "verify" && Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_STATS") != "0";
                if (stats) env["IL2NATIVE_CACHE_STATS"] = "1";
                var captured = new StringWriter();
                var oldErr = Console.Error;
                if (stats && !proc) Console.SetError(TextWriter.Synchronized(captured));
                byte[]? bytes = null;
                string? error = null;
                var sw = Stopwatch.StartNew();
                try { bytes = proc ? InChild(p, env, captured) : WithEnv(env, () => Compile(p, fw, dll!)); }
                catch (Exception e)
                {
                    error = e.GetType().Name + ": " + e.Message.Split('\n')[0];
                    // (the frames that threw, for a failure CI alone shows: a race in the parallel mode, f448)
                    c.Info($"{p.Name} {m.Name}: {e.GetType().Name} at\n      {string.Join("\n      ", (e.StackTrace ?? "").Split('\n').Take(12).Select(l => l.Trim()))}");
                }
                finally { if (stats && !proc) Console.SetError(oldErr); }
                sw.Stop();
                foreach (var line in captured.ToString().Split('\n'))
                    if (line.Contains("cache", StringComparison.OrdinalIgnoreCase)) c.Info($"{p.Name} {m.Name}: {line.TrimEnd()}");
                    else if (line.Trim().Length > 0) oldErr.WriteLine(line.TrimEnd());
                total[m.Name] += sw.ElapsedMilliseconds;
                times.Add($"{m.Name} {sw.ElapsedMilliseconds} ms");
                if (Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_KEEP") is { Length: > 0 } keep && bytes != null)
                { Directory.CreateDirectory(keep); File.WriteAllBytes(Path.Combine(keep, $"{p.Name}.{m.Name}.wasm"), bytes); }
                if (error != null)
                {
                    // (a program that does not compile in the reference mode is the suites' failure, not this mode's: noted, not compared)
                    if (m == modes[0]) { c.Info($"{p.Name}: does not compile ({error}); not compared"); allSame = false; break; }
                    c.True($"{p.Name}: {m.Name} compiles ({error})", false); allSame = false; continue;
                }
                if (m == modes[0]) { reference = bytes; continue; }
                compared++;
                var diff = FirstDifference(reference!, bytes!);
                if (diff >= 0) { allSame = false; c.True($"{p.Name}: {m.Name} makes {modes[0].Name}'s module ({bytes!.Length} B against {reference!.Length} B, first difference at byte {diff})", false); }
            }
            TryDelete(own);
            if (allSame && reference != null) c.True($"{p.Name}: {modes.Count} modes, {reference.Length} B, byte-identical ({string.Join(", ", times)})", true);
            else c.Info($"{p.Name}: {string.Join(", ", times)}");
        }
        if (skipped > 0) c.Info($"{skipped} programs need the framework (node tools/build-corelib.mjs, or IL2NATIVE_FRAMEWORK): skipped");
        var b = Math.Max(1, total[modes[0].Name]);
        c.Info($"compile time per mode, summed over {programs.Count - skipped} programs (Roslyn excluded): " + string.Join(", ", modes.Select(m => $"{m.Name} {total[m.Name] / 1000.0:F1} s ({(double)total[m.Name] / b:F2}x)")));
        c.Info($"{compared} modules compared");
        TryDelete(Path.Combine(s_root, "own"));
        if (Environment.GetEnvironmentVariable("IL2NATIVE_CACHE_SHARED") is not { Length: > 0 }) TryDelete(s_root);
    }

    /// <summary>The program's IL assembly, compiled by Roslyn once for all the modes.</summary>
    static string Assembly(Program p, string? fw) => p.Kind == "stub" ? Build.Program(p.Name, p.Source)
        : RuntimePrograms.Assembly(fw!, p.Name.Replace(".checked", ""), p.Source);

    /// <summary>One compile, configured as the suite that owns the program configures it (EndToEnd.Compile,
    /// EndToEnd.CompileOnFramework, RuntimePrograms.Compile).</summary>
    static byte[] Compile(Program p, string? fw, string dll)
    {
        if (p.Kind == "stub")
        {
            var ctx = new IlContext(TestConfiguration.Browser32);
            ctx.AddAssemblies([Build.CoreLib(), dll]);
            ctx.SetCoreLib();
            var c = new IlCompiler(ctx, TestConfiguration.BuildTarget()) { Checked = p.Checked };
            c.LiveCounter = ctx.SystemModule.GetType("Il2Native.Runtime"u8, "Rt"u8).GetMethods().First(x => x.GetName() == "get_LiveBlocks");
            return c.Compile(ctx.Load(p.Name).EntryPoint!);
        }
        if (p.Kind == "rt") return RuntimePrograms.Compile(fw!, p.Name.Replace(".checked", ""), dll, p.Checked);
        {
            var refs = Directory.GetFiles(fw!, "*.dll");
            var ctx = new IlContext(TestConfiguration.Browser32);
            ctx.AddAssemblies(refs.Append(dll));
            ctx.SetCoreLib();
            var entry = ctx.Load(p.Name).EntryPoint!;
            var lines = p.Source.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            var comp = new IlCompiler(ctx, TestConfiguration.BuildTarget()) { Checked = p.Checked, KeepEscape = true };
            if (lines.Any(l => l.StartsWith("// live: "))) comp.CountObjects = true;
            foreach (var l in lines) if (l.TrimEnd().StartsWith("// keep-metadata: ", StringComparison.Ordinal)) comp.KeepMetadata.Add(l.TrimEnd()["// keep-metadata: ".Length..]);
            if (File.Exists(Path.Combine(fw!, "il2native.natives.txt"))) comp.LoadNatives(Path.Combine(fw!, "il2native.natives.txt"));
            bool stress = p.Source.Contains("// gc-stress", StringComparison.Ordinal);
            var oldStress = Environment.GetEnvironmentVariable("IL2NATIVE_GC_STRESS");
            if (stress) Environment.SetEnvironmentVariable("IL2NATIVE_GC_STRESS", "1");
            bool oldNoThreads = IlCompiler.NoThreads;
            if (p.Source.Contains("// no-threads", StringComparison.Ordinal)) IlCompiler.NoThreads = true;
            bool oldMemStats = Il2Native.IL.Ir.Constants.MemStats;
            if (EndToEnd.LeakCheckOn) Il2Native.IL.Ir.Constants.MemStats = true;
            ConsoleIdiom.Reset();
            try { return comp.Compile(entry); }
            finally { if (stress) Environment.SetEnvironmentVariable("IL2NATIVE_GC_STRESS", oldStress); IlCompiler.NoThreads = oldNoThreads; Il2Native.IL.Ir.Constants.MemStats = oldMemStats; }
        }
    }

    static T WithEnv<T>(Dictionary<string, string?> env, Func<T> f)
    {
        var old = env.Keys.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        foreach (var (k, v) in env) Environment.SetEnvironmentVariable(k, v);
        try { return f(); }
        finally { foreach (var (k, v) in old) Environment.SetEnvironmentVariable(k, v); }
    }

    /// <summary>IL2NATIVE_CACHE_PROC=1: the compile in a child process of this same runner (`cache-one`), with the mode's
    /// switches in its environment.</summary>
    static byte[] InChild(Program p, Dictionary<string, string?> env, TextWriter errors)
    {
        var outFile = Path.Combine(s_root, "proc", p.Name + ".wasm");
        Directory.CreateDirectory(Path.GetDirectoryName(outFile)!);
        File.Delete(outFile);
        var self = Environment.ProcessPath!;
        var psi = new ProcessStartInfo(self) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(self) == "dotnet") psi.ArgumentList.Add(typeof(CacheRunner).Assembly.Location);
        foreach (var a in new[] { "cache-one", p.Name, outFile }) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        using var proc = Process.Start(psi)!;
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        var err = errTask.Result;
        errors.Write(err);
        if (proc.ExitCode != 0 || !File.Exists(outFile)) throw new Exception($"cache-one exited with {proc.ExitCode}: {err.Split('\n').FirstOrDefault(l => l.Length > 0)}");
        return File.ReadAllBytes(outFile);
    }

    /// <summary>`cache-one name out.wasm`: one program compiled as the cache mode compiles it (the child of IL2NATIVE_CACHE_PROC=1).</summary>
    public static int One(string name, string outFile)
    {
        var p = Programs(name).FirstOrDefault(x => x.Name == name) ?? throw new ArgumentException("no program " + name);
        var fw = EndToEnd.FrameworkDir();
        try { File.WriteAllBytes(outFile, Compile(p, fw, Assembly(p, fw))); }
        finally { try { Directory.Delete(Build.Dir, true); } catch { } }
        return 0;
    }

    static int FirstDifference(byte[] a, byte[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        int i = a.AsSpan(0, n).CommonPrefixLength(b.AsSpan(0, n));
        return i < n || a.Length != b.Length ? i : -1;
    }

    static void TryDelete(string dir) { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }
}
