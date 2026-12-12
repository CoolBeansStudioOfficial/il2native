#nullable enable
using System;
using System.Threading;

namespace Il2Native.IL.Ir;

/// <summary>Work over a list fixed beforehand, on every core (docs/MIDDLE-END-PLAN.md, phase B): each item is computed from
/// frozen data into its own object, so the result is the same with one worker and with many. The workers are threads of a
/// deep stack (the passes recurse along dominator trees). A failure is the lowest item's that failed, as a serial loop's.</summary>
public static class Work
{
    /// <summary>The workers a list gets: IL2NATIVE_PROCESSORS when set, else the cores, at most 16.</summary>
    public static int Workers =>
        int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_PROCESSORS"), out int n) && n > 0 ? n : Math.Min(Environment.ProcessorCount, 16);

    public static void Each(int count, Action<int> item, int stackBytes = 256 << 20)
    {
        if (count == 0) return;
        int workers = Math.Min(Workers, Math.Max(1, count / 16));
        int next = -1, failedAt = int.MaxValue;
        Exception? failure = null;
        var gate = new object();
        void Run()
        {
            for (; ; )
            {
                int i = Interlocked.Increment(ref next);
                if (i >= count || i > Volatile.Read(ref failedAt)) return;
                try { item(i); }
                catch (Exception e) { lock (gate) if (i < failedAt) { failedAt = i; failure = e; } }
            }
        }
        var threads = new Thread[workers];
        for (int t = 0; t < workers; t++) { threads[t] = new Thread(Run, stackBytes) { IsBackground = true, Name = "il2native work " + (t + 1) }; threads[t].Start(); }
        foreach (var t in threads) t.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
