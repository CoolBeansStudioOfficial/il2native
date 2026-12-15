#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Il2Native.IL;

/// <summary>PROBE (never on middle-end): IL2NATIVE_SAMPLE=file: a 1 ms sampler of the process's CPU, the marking thread's CPU and
/// the GC's pause, with end-of-stretch marks (P), written to file at exit.</summary>
public static class Probe
{
    static readonly string? s_file = Environment.GetEnvironmentVariable("IL2NATIVE_SAMPLE") is { Length: > 0 } f ? f : null;
    public static bool On => s_file != null;
    static readonly Stopwatch s_clock = Stopwatch.StartNew();
    static readonly List<(double T, string Name)> s_marks = new();
    static readonly List<(double T, double Cpu, double Main, double Pause)> s_samples = new(1 << 16);
    static IntPtr s_main;
    static Thread? s_thread;

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint p);
    [DllImport("kernel32.dll")] static extern IntPtr OpenThread(uint access, int inherit, uint id);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern int GetThreadTimes(IntPtr h, out long c, out long e, out long k, out long u);

    static double MainCpu()
    {
        if (s_main == IntPtr.Zero) return 0;
        GetThreadTimes(s_main, out _, out _, out long k, out long u);
        return (k + u) / 10_000.0;
    }

    /// <summary>The end of a stretch named name.</summary>
    public static void P(string name)
    {
        if (s_file == null) return;
        if (s_thread == null) Start();
        lock (s_marks) s_marks.Add((s_clock.Elapsed.TotalMilliseconds, name));
    }

    static void Start()
    {
        s_main = OpenThread(0x0800 /* THREAD_QUERY_LIMITED_INFORMATION */, 0, GetCurrentThreadId());
        timeBeginPeriod(1);
        var proc = Process.GetCurrentProcess();
        s_thread = new Thread(() =>
        {
            while (true)
            {
                double t = s_clock.Elapsed.TotalMilliseconds, cpu = proc.TotalProcessorTime.TotalMilliseconds, main = MainCpu(), pause = GC.GetTotalPauseDuration().TotalMilliseconds;
                lock (s_samples) s_samples.Add((t, cpu, main, pause));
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

    static bool s_dumped;
    public static void Dump()
    {
        if (s_file == null || s_dumped) return;
        s_dumped = true;
        var sb = new System.Text.StringBuilder();
        lock (s_samples) foreach (var s in s_samples) sb.Append($"S\t{s.T:F2}\t{s.Cpu:F2}\t{s.Main:F2}\t{s.Pause:F2}\n");
        lock (s_marks) foreach (var m in s_marks) sb.Append($"M\t{m.T:F2}\t{m.Name}\n");
        foreach (var (k, a) in s_acc) sb.Append($"A\t{k}\t{a[0] * 1000.0 / Stopwatch.Frequency:F1}\t{a[1]}\n");
        System.IO.File.WriteAllText(s_file, sb.ToString());
    }
}
