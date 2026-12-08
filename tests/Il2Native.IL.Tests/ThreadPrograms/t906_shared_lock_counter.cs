// Locks elided only for objects one thread sees (Lower/MonitorElision.cs): a lock object every worker takes is a shared
// monitor, so the updates it guards are never lost. Here four workers, started together, each add to a counter and a list under one lock.
// IL2NATIVE_NO_MONITOR_LOCAL=1: the same output.
// Each also counts with Interlocked.Increment on a static every worker reaches: the atomic instruction, not the plain one
// (Lower/FunctionLowering.Threads.cs UnsharedLocation). IL2NATIVE_NO_PLAIN_ATOMICS=1: the same output.
// IL2NATIVE_MONITOR_LOCAL_BREAK=1 (every lock taken as thread-local) lets the workers in together: updates are lost.
// IL2NATIVE_PLAIN_ATOMICS_BREAK=1 (Interlocked.Increment's add plain) loses increments.
using System;
using System.Collections.Generic;
using System.Threading;

static class Program
{
    static readonly object s_gate = new();
    static long s_count;
    static int s_atomic;
    static readonly List<int> s_list = new();

    static readonly int[] s_ready = new int[4];
    static volatile bool s_go;

    static void Work(int w)
    {
        Volatile.Write(ref s_ready[w], 1);
        while (!s_go) Thread.SpinWait(1);
        for (int i = 0; i < 20000; i++)
        {
            Interlocked.Increment(ref s_atomic);
            lock (s_gate)
            {
                long c = s_count;
                Thread.SpinWait(10);
                s_count = c + 1;
                if (i % 100 == 0) s_list.Add(w);
            }
        }
    }

    static void Main()
    {
        var ts = new Thread[4];
        for (int w = 0; w < ts.Length; w++) { int k = w; ts[w] = new Thread(() => Work(k)); ts[w].Start(); }
        for (int w = 0; w < ts.Length; w++) while (Volatile.Read(ref s_ready[w]) == 0) Thread.Sleep(1);
        s_go = true;
        foreach (var t in ts) t.Join();
        Console.WriteLine("count " + s_count);
        Console.WriteLine("list " + s_list.Count);
        Console.WriteLine("atomic " + s_atomic);
    }
}
