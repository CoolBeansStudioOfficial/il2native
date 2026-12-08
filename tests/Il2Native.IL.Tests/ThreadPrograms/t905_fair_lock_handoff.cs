// live: 0
// Four threads take one Monitor in short turns, over and over, so a thread woken to enter often finds that another
// came first: it then queues again first in line and the next exit hands it the lock itself (Monitor.TakeContended,
// IL2NATIVE_NO_FAIR_LOCKS turns that off). The lock still excludes: every count adds up, a handed lock is reentrant,
// Wait/Pulse and TryEnter with a timeout go on working beside handed turns.
using System;
using System.Collections.Generic;
using System.Threading;
static class P
{
    static readonly object s_lock = new();
    static readonly Dictionary<int, int> s_map = new();
    static long s_count, s_inside, s_overlaps, s_pulses;
    static void Worker(int id)
    {
        for (int i = 0; i < 20000; i++)
        {
            lock (s_lock)
            {
                if (Interlocked.Increment(ref s_inside) != 1) s_overlaps++;
                lock (s_lock) s_count++;
                s_map[id * 1000000 + i] = i;
                s_map.Remove(id * 1000000 + i - 64);
                Interlocked.Decrement(ref s_inside);
            }
            if ((i & 1023) == 0 && Monitor.TryEnter(s_lock, 50)) { s_pulses++; Monitor.PulseAll(s_lock); Monitor.Exit(s_lock); }
        }
    }
    static void Main()
    {
        var ts = new Thread[4];
        for (int i = 0; i < ts.Length; i++) { int id = i; ts[i] = new Thread(() => Worker(id)); ts[i].Start(); }
        // a Wait beside the turns: woken by the workers' pulses, it gets the lock back every time
        int waits = 0;
        lock (s_lock) while (waits < 3) { Monitor.Wait(s_lock, 100); waits++; }
        foreach (var t in ts) t.Join();
        Console.WriteLine($"count {s_count} overlaps {s_overlaps} map {s_map.Count} waits {waits} pulses>0 {s_pulses > 0}");
    }
}
