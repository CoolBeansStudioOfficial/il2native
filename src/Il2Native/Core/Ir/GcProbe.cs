#nullable enable
using System;
using System.Threading;

namespace Il2Native.IL.Ir;

/// <summary>PROBE (ME-R4.2 part A, never committed): the collector's work and the lock contention since the last call, for the
/// IL2NATIVE_TIMES step lines.</summary>
public static class GcProbe
{
    static long s_alloc = GC.GetTotalAllocatedBytes();
    static TimeSpan s_pause = GC.GetTotalPauseDuration();
    static long s_cont = Monitor.LockContentionCount;
    static readonly int[] s_gc = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
    public static string Tag()
    {
        long a = GC.GetTotalAllocatedBytes(); var p = GC.GetTotalPauseDuration(); long c = Monitor.LockContentionCount;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        var s = $", alloc {(a - s_alloc) >> 20} MB, pause {(p - s_pause).TotalMilliseconds:F0} ms, gc {g0 - s_gc[0]}/{g1 - s_gc[1]}/{g2 - s_gc[2]}, contended {c - s_cont}";
        s_alloc = a; s_pause = p; s_cont = c; s_gc[0] = g0; s_gc[1] = g1; s_gc[2] = g2;
        return s;
    }

    static long s_t = System.Diagnostics.Stopwatch.GetTimestamp();
    static readonly bool s_on = Environment.GetEnvironmentVariable("IL2NATIVE_IL_PHASES") is { Length: > 0 };
    /// <summary>PROBE: "probe t <what> <ms since the last T>".</summary>
    public static void T(string what)
    {
        if (!s_on) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        Console.Error.WriteLine($"probe t {what} {(now - s_t) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1}");
        s_t = now;
    }
    public static void T0() { s_t = System.Diagnostics.Stopwatch.GetTimestamp(); }
    public static readonly long[] s_site = new long[16];
    static readonly long[] s_siteLast = new long[16];
    public readonly struct Held(object o) : IDisposable { public void Dispose() => Monitor.Exit(o); }
    public static Held L(object o, int site)
    {
        if (!Monitor.TryEnter(o)) { Interlocked.Increment(ref s_site[site]); Monitor.Enter(o); }
        return new Held(o);
    }
    public static string Sites()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < s_site.Length; i++) { long v = Interlocked.Read(ref s_site[i]); if (v != s_siteLast[i]) sb.Append($"	site{i}={v - s_siteLast[i]}"); s_siteLast[i] = v; }
        return sb.ToString();
    }
}
