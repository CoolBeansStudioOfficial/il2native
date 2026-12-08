// live: 0
// Two producers and two consumers on one lock with Wait, Pulse and PulseAll, beside two threads that only take and let
// go of the same lock in a loop (they barge in and keep the waiters' turns contended; now and then they hold it a while
// so waiters sleep). Every item is made once and taken once, in order per producer, and nothing waits forever.
using System;
using System.Collections.Generic;
using System.Threading;

static class Program
{
    static readonly object s_gate = new object();
    static readonly Queue<long> s_q = new Queue<long>();
    static volatile bool s_done;
    static long s_sum, s_taken, s_barges;
    static readonly long[] s_last = { -1, -1 };
    static int s_order, s_inside, s_bad;

    const int PerProducer = 20000;

    static void Producer(int id)
    {
        for (int i = 0; i < PerProducer; i++)
        {
            lock (s_gate)
            {
                while (s_q.Count >= 16) Monitor.Wait(s_gate);
                s_q.Enqueue(((long)id << 32) | (uint)i);
                if ((i & 7) == 0) Monitor.PulseAll(s_gate); else Monitor.Pulse(s_gate);
            }
        }
    }

    static void Consumer()
    {
        while (true)
        {
            lock (s_gate)
            {
                while (s_q.Count == 0)
                {
                    if (s_taken == 2L * PerProducer) { Monitor.PulseAll(s_gate); return; }
                    Monitor.Wait(s_gate, 10);
                }
                long v = s_q.Dequeue();
                int p = (int)(v >> 32), n = (int)v;
                if (s_last[p] + 1 != n) s_order++;
                s_last[p] = n;
                s_sum += n;
                s_taken++;
                Monitor.PulseAll(s_gate);
            }
        }
    }

    static void Barger(int id)
    {
        int i = 0;
        while (!s_done)
        {
            lock (s_gate)
            {
                if (++s_inside != 1) s_bad++;
                s_barges++;
                if ((++i % 4000) == id) Thread.Sleep(2);
                s_inside--;
            }
        }
    }

    static void Main()
    {
        var bargers = new Thread[2];
        for (int i = 0; i < 2; i++) { int id = i; bargers[i] = new Thread(() => Barger(id)); bargers[i].Start(); }
        var ts = new Thread[4];
        for (int i = 0; i < 2; i++) { int id = i; ts[i] = new Thread(() => Producer(id)); ts[i].Start(); }
        for (int i = 2; i < 4; i++) { ts[i] = new Thread(Consumer); ts[i].Start(); }
        foreach (var t in ts) t.Join();
        s_done = true;
        foreach (var t in bargers) t.Join();
        long expect = 2L * PerProducer * (PerProducer - 1) / 2;
        Console.WriteLine("taken " + s_taken + " sum right " + (s_sum == expect) + " out of order " + s_order + " left " + s_q.Count
            + " barged " + (s_barges > 0) + " two inside " + s_bad + " held after: " + Monitor.IsEntered(s_gate));
    }
}
