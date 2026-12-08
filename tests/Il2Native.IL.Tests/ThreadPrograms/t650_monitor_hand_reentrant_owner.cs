// live: 0
// Four threads take one lock over and over, often reentrant (depth 1 to 3, with an inner Monitor.Wait(0) that lets
// go and takes back the whole depth), and sometimes hold it long enough that the waiters stop spinning and sleep; so
// exits hand the lock to waiters that lost their turn, both looking and asleep. The owner re-entering is never handed
// away: inside the lock nobody else is, the depth is right after each exit, and every update counts.
using System;
using System.Threading;

static class Program
{
    static readonly object s_gate = new object();
    static long s_count;
    static int s_inside, s_bad, s_depthBad;

    static void Enter(int depth, int i)
    {
        lock (s_gate)
        {
            if (++s_inside != 1) s_bad++;
            if (depth > 1) { s_inside--; Enter(depth - 1, i); s_inside++; }
            else
            {
                s_count++;
                if ((i & 63) == 5) { s_inside--; Monitor.Wait(s_gate, 0); if (++s_inside != 1) s_bad++; }
                if ((i & 1023) == 7) Thread.Sleep(1);
            }
            if (!Monitor.IsEntered(s_gate)) s_depthBad++;
            s_inside--;
        }
    }

    static void Work(int id)
    {
        for (int i = 0; i < 20000; i++)
        {
            Enter(1 + (i + id) % 3, i);
            if (Monitor.IsEntered(s_gate)) s_depthBad++;
        }
    }

    static void Main()
    {
        var ts = new Thread[4];
        for (int i = 0; i < 4; i++) { int id = i; ts[i] = new Thread(() => Work(id)); ts[i].Start(); }
        foreach (var t in ts) t.Join();
        Console.WriteLine("count " + s_count + " two inside " + s_bad + " depth wrong " + s_depthBad + " held after: " + Monitor.IsEntered(s_gate));
    }
}
