using System.Diagnostics;

namespace Il2Native.IL.Tests;

/// <summary>The suite's program compiles (T2, docs/MIDDLE-END-REARCH.md section 5): a test program's assembly compiled to a module by the
/// compiler compiled ahead of time against NativeAOT (artifacts/il2native-aot/il2native.exe, dotnet publish src/Il2Native.Cli -c Release
/// -r win-x64 -p:Aot=true -o artifacts/il2native-aot), run as a process of its own, as a user runs it: the apples-to-apples build against
/// NativeAOT until the self-hosted compiler exists. What the in-process compile was given goes through the command line (--checked,
/// --no-threads, --gc-stress, --keep-metadata) or through the environment the compiler reads itself (IL2NATIVE_MEMSTATS,
/// IL2NATIVE_IL_COUNT_OBJECTS, IL2NATIVE_DROP_STATS, ...: the process inherits the worker's). The module is byte for byte the in-process
/// compiler's for the same program and build.
/// IL2NATIVE_TESTS_COMPILER: the compiler's path (tools/il-tests.mjs sets it after checking that it is newer than the compiler's sources);
/// else the repository's artifacts/il2native-aot. There is no fallback to the in-process compiler: a missing compiler fails the job.</summary>
static class AotCompiler
{
    public static string Exe
    {
        get
        {
            if (Environment.GetEnvironmentVariable("IL2NATIVE_TESTS_COMPILER") is { Length: > 0 } e) return e;
            return Path.Combine(EndToEnd.RepoRoot, "artifacts", "il2native-aot", OperatingSystem.IsWindows() ? "il2native.exe" : "il2native");
        }
    }

    /// <summary>The compiler's workers in each compile (IL2NATIVE_PROCESSORS of its process): the runner's "threads N" line before a job
    /// (tools/il-tests.mjs --threads, --heavy-threads); null: the worker's environment's (the compiler's default when unset).</summary>
    public static int? Threads;

    /// <summary>The compile running now, its working set added to the worker's in the runner's memory lines (Program.cs Worker), and the
    /// largest working set a compile of this worker has had (the "\u0001end" line's peak adds it).</summary>
    static Process? s_current;
    static long s_peak;
    public static long CurrentWorkingSet() { try { var p = s_current; if (p == null) return 0; p.Refresh(); return p.HasExited ? 0 : p.WorkingSet64; } catch { return 0; } }
    public static long PeakWorkingSet => Interlocked.Read(ref s_peak);

    /// <summary>The compile failed: the message the compiler gave (its "il2native: error: " line onwards, as the in-process compile's
    /// exception had it), or its whole output.</summary>
    public sealed class Failed(string message) : Exception(message);

    /// <summary>A program's assembly (alone in its directory: the command line takes every assembly next to the main one into the
    /// program) to a module at `output`; native libraries and other files the module needs are written beside it. Its bytes.</summary>
    public static byte[] Compile(string dll, string output, string framework, bool isChecked, bool noThreads = false, bool gcStress = false,
        IEnumerable<string>? keepMetadata = null, IReadOnlyDictionary<string, string>? env = null)
    {
        var exe = Exe;
        if (!File.Exists(exe)) throw new Exception($"no compiler compiled ahead of time at {exe} (dotnet publish src/Il2Native.Cli -c Release -r win-x64 -p:Aot=true -o artifacts/il2native-aot)");
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
        foreach (var a in new[] { dll, "-o", output, "--framework", framework }) psi.ArgumentList.Add(a);
        if (isChecked) psi.ArgumentList.Add("--checked");
        if (noThreads) psi.ArgumentList.Add("--no-threads");
        if (gcStress) psi.ArgumentList.Add("--gc-stress");
        foreach (var k in keepMetadata ?? []) { psi.ArgumentList.Add("--keep-metadata"); psi.ArgumentList.Add(k); }
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
        if (Threads is int n) psi.Environment["IL2NATIVE_PROCESSORS"] = n.ToString();
        File.Delete(output);
        long t0 = Stopwatch.GetTimestamp();
        using var p = Process.Start(psi)!;
        s_current = p;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        // (its working set sampled while it runs: the largest is the worker's peak's share, the runner's memory budget)
        while (!p.WaitForExit(250)) Sample(p);
        p.WaitForExit();
        s_current = null;
        JobStats.Add(ref JobStats.CompilerTicks, t0); Interlocked.Increment(ref JobStats.CompilerCount);
        try { Interlocked.Add(ref JobStats.CompilerCpuMs, (long)p.TotalProcessorTime.TotalMilliseconds); } catch (InvalidOperationException) { }
        var err = stderr.Result.Replace("\r\n", "\n");
        var text = stdout.Result.Replace("\r\n", "\n") + err;
        if (Environment.GetEnvironmentVariable("IL2NATIVE_TEST_WARNINGS") == "1") foreach (var l in text.Split('\n').Where(l => l.Contains("warning", StringComparison.OrdinalIgnoreCase)).Distinct()) Console.WriteLine("   W: " + l);
        if (p.ExitCode != 0 || !File.Exists(output))
        {
            const string mark = "il2native: error: ";
            int at = err.IndexOf(mark, StringComparison.Ordinal);
            // (an out-of-memory end is named so: the runner runs the job again alone, in a heavy process, tools/il-tests.mjs)
            var oom = at < 0 && text.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ? " (OutOfMemoryException)" : "";
            throw new Failed(at >= 0 ? err[(at + mark.Length)..].TrimEnd('\n') : $"il2native exit {p.ExitCode}: {text.Trim()}{oom}");
        }
        return File.ReadAllBytes(output);
    }

    static void Sample(Process p)
    {
        try
        {
            p.Refresh();
            long ws = p.PeakWorkingSet64;
            for (long old = Interlocked.Read(ref s_peak); ws > old; old = Interlocked.Read(ref s_peak))
                if (Interlocked.CompareExchange(ref s_peak, ws, old) == old) break;
        }
        catch (InvalidOperationException) { }
    }
}

/// <summary>The worker's child processes (the compiler, node, ilasm) end with it (Windows: a job object that kills what it holds when the
/// worker's handle to it closes, at the worker's exit): a job the runner ends for its time limit leaves no compile running.</summary>
static partial class ChildrenEndWithWorker
{
    static nint s_job;

    public static void Arm()
    {
        if (!OperatingSystem.IsWindows()) return;
        s_job = CreateJobObjectW(0, 0);
        if (s_job == 0) return;
        // (JOBOBJECT_EXTENDED_LIMIT_INFORMATION, x64: LimitFlags at 16; JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE 0x2000; class 9)
        var info = new byte[144];
        BitConverter.TryWriteBytes(info.AsSpan(16), 0x2000u);
        unsafe { fixed (byte* b = info) { if (SetInformationJobObject(s_job, 9, (nint)b, (uint)info.Length) == 0) return; } }
        AssignProcessToJobObject(s_job, Process.GetCurrentProcess().Handle);
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial nint CreateJobObjectW(nint attributes, nint name);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial int SetInformationJobObject(nint job, int infoClass, nint info, uint length);
    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")] private static partial int AssignProcessToJobObject(nint job, nint process);
}
