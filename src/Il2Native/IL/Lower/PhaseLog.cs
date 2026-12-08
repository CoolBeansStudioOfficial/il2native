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
        s_last = s_clock.ElapsedMilliseconds;
        s_allocLast = GC.GetTotalAllocatedBytes();
        s_pauseLast = GC.GetTotalPauseDuration();
    }

    // (the phase's allocations and collector pauses: the bytes are exact whatever else runs on the machine)
    static long s_allocLast;
    static TimeSpan s_pauseLast;

    static string? s_pause = Environment.GetEnvironmentVariable("IL2NATIVE_IL_PHASES_PAUSE") is { Length: > 0 } p ? p : null;

    static readonly List<(string Name, WeakReference Ref)> s_tracked = [];

    /// <summary>With IL2NATIVE_IL_PHASES=2 or more, each mark names the tracked objects still alive (a round's compiler
    /// that should have been let go, say).</summary>
    public static void Track(string name, object o) { if (s_level >= 2) s_tracked.Add((name, new WeakReference(o))); }
}
