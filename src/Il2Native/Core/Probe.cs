#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Il2Native.IL;

/// <summary>PROBE (never on middle-end): IL2NATIVE_SAMPLE=file: a 1 ms sampler of the process's CPU, the GC's pause and the pool's
/// busy workers, with marks (P), pool jobs (J) and engine batches (B), written to file at exit.</summary>
public static class Probe
{
    static readonly string? s_file = Environment.GetEnvironmentVariable("IL2NATIVE_SAMPLE") is { Length: > 0 } f ? f : null;
    public static bool On => s_file != null;
    static readonly Stopwatch s_clock = Stopwatch.StartNew();
    static readonly List<(double T, string Name)> s_marks = new();
    static readonly List<(double T, double Cpu, double Pause, int Busy)> s_samples = new(1 << 16);
    static readonly List<string> s_jobs = new();
    static Thread? s_thread;
    // (per worker: 1 while it runs an item; 16 ints apart)
    public static readonly int[] Busy = new int[64 * 16];

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint p);

    public static double Now => s_clock.Elapsed.TotalMilliseconds;
    public static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>The end of a stretch named name.</summary>
    public static void P(string name)
    {
        if (s_file == null) return;
        if (s_thread == null) Start();
        lock (s_marks) s_marks.Add((Now, name));
    }

    public static void Job(double t0, double t1, int count, int limit, long sum, long max, int takers, string site)
    {
        if (s_file == null) return;
        lock (s_jobs) s_jobs.Add($"J\t{t0:F2}\t{t1:F2}\t{count}\t{limit}\t{Ms(sum):F2}\t{Ms(max):F2}\t{takers}\t{site}");
    }

    public static void Rec(string line)
    {
        if (s_file == null) return;
        lock (s_jobs) s_jobs.Add(line);
    }

    static void Start()
    {
        timeBeginPeriod(1);
        var proc = Process.GetCurrentProcess();
        s_thread = new Thread(() =>
        {
            while (true)
            {
                int busy = 0;
                for (int i = 0; i < Busy.Length; i += 16) busy += Volatile.Read(ref Busy[i]) > 0 ? 1 : 0;
                proc.Refresh();
                double t = Now, cpu = proc.TotalProcessorTime.TotalMilliseconds, pause = GC.GetTotalPauseDuration().TotalMilliseconds;
                lock (s_samples) s_samples.Add((t, cpu, pause, busy));
                Thread.Sleep(1);
            }
        }) { IsBackground = true, Name = "probe sampler", Priority = ThreadPriority.Highest };
        s_thread.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Dump();
    }

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long[]> s_acc = new();
    /// <summary>A timestamp (0 when off).</summary>
    public static long T0() => s_file == null ? 0 : Stopwatch.GetTimestamp();
    /// <summary>Adds the time since t0 to the accumulator name.</summary>
    public static void A(string name, long t0)
    {
        if (s_file == null) return;
        var a = s_acc.GetOrAdd(name, _ => new long[2]);
        Interlocked.Add(ref a[0], Stopwatch.GetTimestamp() - t0);
        Interlocked.Increment(ref a[1]);
    }
    public static void Count(string name, long n = 1)
    {
        if (s_file == null) return;
        var a = s_acc.GetOrAdd(name, _ => new long[2]);
        Interlocked.Add(ref a[1], n);
    }

    static bool s_dumped;
    public static void Dump()
    {
        if (s_file == null || s_dumped) return;
        s_dumped = true;
        var sb = new System.Text.StringBuilder();
        lock (s_samples) foreach (var s in s_samples) sb.Append($"S\t{s.T:F2}\t{s.Cpu:F2}\t{s.Pause:F2}\t{s.Busy}\n");
        lock (s_marks) foreach (var m in s_marks) sb.Append($"M\t{m.T:F2}\t{m.Name}\n");
        lock (s_jobs) foreach (var j in s_jobs) sb.Append(j).Append('\n');
        foreach (var (k, a) in s_acc) sb.Append($"A\t{k}\t{a[0] * 1000.0 / Stopwatch.Frequency:F1}\t{a[1]}\n");
        System.IO.File.WriteAllText(s_file, sb.ToString());
    }
}
