// live: 0
// TryEnter with timeouts of 0, 1 and 3 ms on a lock that others hold briefly, in a loop, and sometimes for 5 ms: so a
// waiter's time runs out while exits are handing the lock on. A TryEnter that returns false does not own the lock (an
// Exit then throws SynchronizationLockException, and no later exit hands it the lock); one that returns true is alone
// inside. The program prints only what .NET guarantees.
using System;
using System.Threading;

static class Program
{
    static readonly object s_gate = new object();
    static long s_inTotal;
    static int s_inside, s_bad, s_ownedAfterFail, s_exitDidNotThrow, s_got, s_missed;

    static void Holder(int id)
    {
        for (int i = 0; i < 6000; i++)
        {
            lock (s_gate)
            {
                if (++s_inside != 1) s_bad++;
                s_inTotal++;
                if ((i % 1500) == id) Thread.Sleep(5);
                s_inside--;
            }
        }
    }

    static void Trier(int id)
    {
        int[] timeouts = { 0, 1, 3 };
        for (int i = 0; i < 3000; i++)
        {
            bool taken = false;
            Monitor.TryEnter(s_gate, timeouts[(i + id) % 3], ref taken);
            if (taken)
            {
                try { if (++s_inside != 1) s_bad++; s_inTotal++; Interlocked.Increment(ref s_got); s_inside--; }
                finally { Monitor.Exit(s_gate); }
            }
            else
            {
                Interlocked.Increment(ref s_missed);
                if (Monitor.IsEntered(s_gate)) Interlocked.Increment(ref s_ownedAfterFail);
                if ((i & 255) == 0)
                {
                    try { Monitor.Exit(s_gate); Interlocked.Increment(ref s_exitDidNotThrow); }
                    catch (SynchronizationLockException) { }
                }
            }
            if (Monitor.IsEntered(s_gate)) Interlocked.Increment(ref s_ownedAfterFail);
        }
    }

    static void Main()
    {
        var ts = new Thread[4];
        for (int i = 0; i < 2; i++) { int id = i; ts[i] = new Thread(() => Holder(id)); ts[i].Start(); }
        for (int i = 2; i < 4; i++) { int id = i; ts[i] = new Thread(() => Trier(id)); ts[i].Start(); }
        foreach (var t in ts) t.Join();
        Console.WriteLine("tries " + (s_got + s_missed) + " total right " + (s_inTotal == 12000 + s_got) + " two inside " + s_bad
            + " owned after a failed try " + s_ownedAfterFail + " exit without owning did not throw " + s_exitDidNotThrow
            + " held after: " + Monitor.IsEntered(s_gate));
    }
}
