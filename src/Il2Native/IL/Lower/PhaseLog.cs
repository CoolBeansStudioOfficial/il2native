#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace Il2Native.IL.Lower;

/// <summary>The compiler's own cost per phase (IL2NATIVE_IL_PHASES=1: each phase's end on stderr with the time since the
/// last mark, the process's private bytes now and at their peak, the managed heap, and the bytes allocated and the
/// collector's pauses since the last mark; =2 also the heap live after a
/// full collection, which says what the phase left held; =3 also a progress line every 10 s). IL2NATIVE_IL_MEM_LIMIT=&lt;MB&gt;: a watchdog that ends the
/// process with a message when its private bytes pass the limit (sampled every 250 ms).</summary>
public static class PhaseLog
{
    static readonly int s_level = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_IL_PHASES"), out var l) ? l : 0;
    public static bool On => s_level > 0;
    /// <summary>Seconds since the compiler started (the rounds trace's stamp).</summary>
    public static string Stamp => s_clock.Elapsed.TotalSeconds.ToString("F1");
    static readonly Stopwatch s_clock = Stopwatch.StartNew();
    static long s_last;
    static Timer? s_watch;

    /// <summary>Methods lowered so far (the progress line's count).</summary>
    public static int Lowered;
    static long s_progressAt;

    /// <summary>Starts the watchdog when IL2NATIVE_IL_MEM_LIMIT is set (once), and with IL2NATIVE_IL_PHASES=3 a progress
    /// line every 10 s.</summary>
    public static void Watch()
    {
        long mb = long.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_IL_MEM_LIMIT"), out var x) ? x : 0;
        if (s_watch != null || mb <= 0 && s_level < 3) return;
        long limit = mb > 0 ? mb << 20 : long.MaxValue;
        s_watch = new Timer(_ =>
        {
            using var p = Process.GetCurrentProcess();
            if (s_level >= 3 && s_clock.ElapsedMilliseconds - s_progressAt >= 10_000)
            {
                s_progressAt = s_clock.ElapsedMilliseconds;
                Console.Error.WriteLine($"progress at {s_clock.Elapsed.TotalSeconds,7:F1} s: {Lowered} methods lowered, private {p.PrivateMemorySize64 >> 20} MB, heap {GC.GetGCMemoryInfo().HeapSizeBytes >> 20} MB");
            }
            if (p.PrivateMemorySize64 > limit)
            {
                Console.Error.WriteLine($"il2native: error: private bytes {p.PrivateMemorySize64 >> 20} MB passed IL2NATIVE_IL_MEM_LIMIT={mb} MB at {s_clock.Elapsed.TotalSeconds:F1} s");
                Environment.Exit(3);
            }
        }, null, 250, 250);
    }

    /// <summary>A start-up mark (ME-D.1, R5: start to first import in 50 ms): "start &lt;what&gt;" with the milliseconds since the
    /// process started (Windows' creation time of the process, as Process.StartTime gives it, compiled ahead of time too)
    /// and on the phase clock. The command line marks its first line ("main"), the library its Compile ("compile") and the
    /// importer its first body ("first import"). A no-op unless IL2NATIVE_IL_PHASES is set. (The line is no "phase" line:
    /// the speed gate does not count it in any stage.)</summary>
    public static void Startup(string what)
    {
        if (s_level == 0) return;
        double since;
        try { using var p = Process.GetCurrentProcess(); since = (DateTime.Now - p.StartTime).TotalMilliseconds; }
        catch (Exception e) when (e is PlatformNotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception) { since = -1; }
        Console.Error.WriteLine($"start {what,-26} {since,7:F0} ms since the process started  at {s_clock.ElapsedMilliseconds / 1000.0,7:F3} s on the phase clock");
    }

    /// <summary>The end of a phase (a no-op unless IL2NATIVE_IL_PHASES is set).</summary>
    public static void Mark(string phase)
    {
        if (s_level == 0) return;
        long now = s_clock.ElapsedMilliseconds;
        long live = s_level >= 2 ? GC.GetTotalMemory(true) >> 20 : -1;
        var alive = s_level >= 2 ? string.Join(",", s_tracked.Where(t => t.Ref.IsAlive).Select(t => t.Name)) : "";
        long priv, peak;
        // (a self-hosted compiler has no process to ask: its memory is the module's linear memory, its heap what is in use)
        try { using var p = Process.GetCurrentProcess(); priv = p.PrivateMemorySize64; peak = p.PeakPagedMemorySize64; }
        catch (PlatformNotSupportedException) { priv = peak = GC.GetGCMemoryInfo().TotalCommittedBytes; }
        Console.Error.WriteLine($"phase {phase,-28} {now - s_last,7} ms  at {now / 1000.0,7:F1} s  private {priv >> 20,6} MB  peak {peak >> 20,6} MB  heap {GC.GetGCMemoryInfo().HeapSizeBytes >> 20,6} MB  allocated {(GC.GetTotalAllocatedBytes() - s_allocLast) >> 20,6} MB  gc pause {(GC.GetTotalPauseDuration() - s_pauseLast).TotalMilliseconds,6:F0} ms{(live >= 0 ? $"  live {live,6} MB  held {alive}" : "")}");
        // (IL2NATIVE_IL_PHASES_PAUSE=text: at the first mark whose name contains it, 30 s to take a dump of the process)
        if (s_pause != null && phase.Contains(s_pause, StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"phase pause: pid {Environment.ProcessId}");
            s_pause = null;
            Thread.Sleep(30_000);
        }
        Cpu(phase, now - s_last);
        s_last = s_clock.ElapsedMilliseconds;
        s_allocLast = GC.GetTotalAllocatedBytes();
        s_pauseLast = GC.GetTotalPauseDuration();
    }

    // ---- ME-P, the profile: what each phase cost in CPU, by thread, and the timers below, on a second line per mark ("cpu\t...")

    /// <summary>The timers of the profile (IL2NATIVE_IL_PHASES): time summed over the threads that ran the code, and how often.
    /// They nest: an import made by lowering is in Il, Sccp, ... and in LowerMethod too.</summary>
    public enum T
    {
        Il, Idioms, ToNodes, Sccp, Summary, ImportCache, ExecCalls, Facets, EngineMethod, EngineOther, EngineRegister, EngineReplay, EngineRun, EnginePar,
        LowerMethod, LowerMerge, LowerShape, LowerPlan, LowerCode, LowerJobs, LowerJoin, Count
    }
    static readonly long[] s_ticks = new long[(int)T.Count], s_counts = new long[(int)T.Count], s_ticksLast = new long[(int)T.Count], s_countsLast = new long[(int)T.Count];

    /// <summary>A timer's start (0 when the phases are off).</summary>
    public static long Start() => s_level == 0 ? 0 : Stopwatch.GetTimestamp();
    /// <summary>A timer's end: the time since start is added to it, on any thread.</summary>
    public static void End(T what, long start)
    {
        if (s_level == 0) return;
        Interlocked.Add(ref s_ticks[(int)what], Stopwatch.GetTimestamp() - start);
        Interlocked.Increment(ref s_counts[(int)what]);
    }

    /// <summary>The host's name of an OS thread (the tests' host reads Windows' thread description: ".NET Server GC", ".NET TP Worker", ...).</summary>
    public static Func<int, string?>? ThreadName;
    /// <summary>The OS id of the thread the compile runs on, when the host gives it ("main" in the profile's lines).</summary>
    public static int MainThread = -1;
    static readonly Dictionary<int, (string Name, double Ms)> s_threads = new();
    static double s_cpuLast, s_jitLast;
    static long s_jitCountLast, s_contentionLast;
    static readonly int[] s_gcLast = new int[3];
    static bool s_cpuStarted;

    static void Cpu(string phase, long wallMs)
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            using var p = Process.GetCurrentProcess();
            if (!s_cpuStarted)
            {
                s_cpuStarted = true;
                sb.Append($"cpu\tstart\tprocess started {(DateTime.Now - p.StartTime).TotalMilliseconds - s_clock.ElapsedMilliseconds:F0} ms before the phase clock\tcores={Environment.ProcessorCount}\tserverGC={System.Runtime.GCSettings.IsServerGC}\n");
            }
            double total = p.TotalProcessorTime.TotalMilliseconds;
            // (each thread's CPU since the last mark, by the host's name for it; a thread that ended between two marks is in "total" only)
            var byName = new SortedDictionary<string, (double Ms, int Threads, int Busy)>(StringComparer.Ordinal);
            int main = MainThread;
            foreach (ProcessThread t in p.Threads)
            {
                double ms;
                try { ms = t.TotalProcessorTime.TotalMilliseconds; } catch (Exception) { continue; }
                if (!s_threads.TryGetValue(t.Id, out var was))
                {
                    string? name = t.Id == main ? "main" : null;
                    try { name ??= ThreadName?.Invoke(t.Id); } catch (Exception) { }
                    was = (name is { Length: > 0 } ? name : "unnamed", 0);
                }
                double d = ms - was.Ms;
                s_threads[t.Id] = (was.Name, ms);
                var b = byName.GetValueOrDefault(was.Name);
                byName[was.Name] = (b.Ms + d, b.Threads + 1, b.Busy + (d >= wallMs * 0.1 && d >= 5 ? 1 : 0));
            }
            sb.Append($"cpu\t{phase.Trim()}\twall={wallMs}\tcpu={total - s_cpuLast:F0}");
            s_cpuLast = total;
            foreach (var (name, b) in byName) if (b.Ms >= 0.5) sb.Append($"\t[{name}]={b.Ms:F0}/{b.Busy}of{b.Threads}");
        }
        catch (Exception e) when (e is PlatformNotSupportedException or InvalidOperationException or System.ComponentModel.Win32Exception) { sb.Append($"cpu\t{phase.Trim()}\twall={wallMs}"); }
        double jit = System.Runtime.JitInfo.GetCompilationTime().TotalMilliseconds;
        long jitCount = System.Runtime.JitInfo.GetCompiledMethodCount(), contention = Monitor.LockContentionCount;
        sb.Append($"\tjit={jit - s_jitLast:F0}\tjitted={jitCount - s_jitCountLast}\tcontended={contention - s_contentionLast}");
        s_jitLast = jit; s_jitCountLast = jitCount; s_contentionLast = contention;
        for (int g = 0; g < 3; g++) { int c = GC.CollectionCount(g); sb.Append($"\tgen{g}={c - s_gcLast[g]}"); s_gcLast[g] = c; }
        { long pc = Interlocked.Read(ref EngineParContended); sb.Append($"\tparContended={pc - s_parContLast}"); s_parContLast = pc; sb.Append(Il2Native.IL.Ir.GcProbe.Sites()); }
        sb.Append($"\talloc={(GC.GetTotalAllocatedBytes() - s_allocLast) >> 20}\tpause={(GC.GetTotalPauseDuration() - s_pauseLast).TotalMilliseconds:F0}");
        for (int i = 0; i < (int)T.Count; i++)
        {
            long ticks = Interlocked.Read(ref s_ticks[i]), n = Interlocked.Read(ref s_counts[i]);
            if (n != s_countsLast[i]) sb.Append($"\t{(T)i}={(ticks - s_ticksLast[i]) * 1000.0 / Stopwatch.Frequency:F0}/{n - s_countsLast[i]}");
            s_ticksLast[i] = ticks; s_countsLast[i] = n;
        }
        Console.Error.WriteLine(sb.ToString());
    }

    // (the phase's allocations and collector pauses: the bytes are exact whatever else runs on the machine)
    static long s_allocLast;
    public static long EngineParContended; static long s_parContLast;
    static TimeSpan s_pauseLast;

    static string? s_pause = Environment.GetEnvironmentVariable("IL2NATIVE_IL_PHASES_PAUSE") is { Length: > 0 } p ? p : null;

    /// <summary>PROBE (ME-R4.2 part A, never committed): the collector's configuration and the whole run's totals.</summary>
    public static void Summary()
    {
        if (s_level == 0) return;
        var sb = new System.Text.StringBuilder("gcsum");
        foreach (var (k, v) in GC.GetConfigurationVariables().OrderBy(x => x.Key)) sb.Append($"\t{k}={v}");
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        sb.Append($"\tgen0={GC.CollectionCount(0)}\tgen1={GC.CollectionCount(1)}\tgen2={GC.CollectionCount(2)}\tpauseMs={GC.GetTotalPauseDuration().TotalMilliseconds:F0}\twallMs={s_clock.ElapsedMilliseconds}\tallocMB={GC.GetTotalAllocatedBytes() >> 20}");
        sb.Append($"\tlastPausePct={info.PauseTimePercentage:F1}\tcontended={Monitor.LockContentionCount}\tpoolThreads={ThreadPool.ThreadCount}\tpoolItems={ThreadPool.CompletedWorkItemCount}");
        try { using var p = Process.GetCurrentProcess(); sb.Append($"\tpeakWsMB={p.PeakWorkingSet64 >> 20}\tpeakPrivMB={p.PeakPagedMemorySize64 >> 20}\tcpuMs={p.TotalProcessorTime.TotalMilliseconds:F0}\tthreads={p.Threads.Count}"); } catch (Exception) { }
        foreach (var k in new[] { GCKind.Ephemeral, GCKind.FullBlocking, GCKind.Background })
        {
            var g = GC.GetGCMemoryInfo(k);
            sb.Append($"\t{k}:idx={g.Index},pauses={string.Join("+", g.PauseDurations.ToArray().Select(d => d.TotalMilliseconds.ToString("F0")))},heap={g.HeapSizeBytes >> 20}");
        }
        Console.Error.WriteLine(sb.ToString());
    }

    static readonly List<(string Name, WeakReference Ref)> s_tracked = [];

    /// <summary>With IL2NATIVE_IL_PHASES=2 or more, each mark names the tracked objects still alive (a round's compiler
    /// that should have been let go, say).</summary>
    public static void Track(string name, object o) { if (s_level >= 2) s_tracked.Add((name, new WeakReference(o))); }
}
