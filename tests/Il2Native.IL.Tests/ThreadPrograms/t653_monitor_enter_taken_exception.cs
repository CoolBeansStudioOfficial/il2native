// live: 0
// Monitor.Enter(o, ref taken) with an exception thrown inside the lock now and then, under contention from three other
// threads (lock statements, so the compiler's Enter(o, ref taken) and finally-Exit): the finally lets go every time, the
// lock is never left held, nobody else is ever inside with the owner, and every exception is caught by its thread.
using System;
using System.Threading;

static class Program
{
    static readonly object s_gate = new object();
    static long s_count;
    static int s_inside, s_bad, s_caught, s_heldInCatch;

    static void Work(int id)
    {
        for (int i = 0; i < 30000; i++)
        {
            try
            {
                bool taken = false;
                try
                {
                    Monitor.Enter(s_gate, ref taken);
                    if (++s_inside != 1) s_bad++;
                    s_count++;
                    if ((i + id) % 97 == 0) { s_inside--; throw new InvalidOperationException("boom " + id); }
                    s_inside--;
                }
                finally { if (taken) Monitor.Exit(s_gate); }
            }
            catch (InvalidOperationException e) when (e.Message == "boom " + id)
            {
                Interlocked.Increment(ref s_caught);
                if (Monitor.IsEntered(s_gate)) Interlocked.Increment(ref s_heldInCatch);
            }
        }
    }

    static void Main()
    {
        var ts = new Thread[4];
        for (int i = 0; i < 4; i++) { int id = i; ts[i] = new Thread(() => Work(id)); ts[i].Start(); }
        foreach (var t in ts) t.Join();
        int expect = 0;
        for (int id = 0; id < 4; id++) for (int i = 0; i < 30000; i++) if ((i + id) % 97 == 0) expect++;
        Console.WriteLine("count " + s_count + " caught right " + (s_caught == expect) + " held in catch " + s_heldInCatch
            + " two inside " + s_bad + " held after: " + Monitor.IsEntered(s_gate));
    }
}
