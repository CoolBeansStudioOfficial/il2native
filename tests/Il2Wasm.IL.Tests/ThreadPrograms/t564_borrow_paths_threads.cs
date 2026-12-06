// Shift 2 piece 2 (SHIFT-2.md 2.2, R3): proof 2 is unchanged by the path alias test. Uniqueness is about heap in-degree,
// not about threads: a borrow of `s_shared.Tag` while a worker overwrites `s_shared.Tag` keeps its count, and a borrow of a
// field of an object only this thread can reach holds. The worker and the main thread exchange objects under a lock; the
// sums check that nothing read was freed under the reader.
using System;
using System.Threading;

sealed class Box { public long V; public Box(long v) { V = v; } }
sealed class Holder { public Box Tag = new Box(1); }

static class P
{
    static Holder s_shared = new();
    static readonly object s_lock = new();
    static volatile bool s_stop;

    static void Worker()
    {
        for (int i = 0; i < 20000; i++) { var b = new Box(1); lock (s_lock) s_shared.Tag = b; }
        s_stop = true;
    }

    static long Read(Holder h)
    {
        long s = 0;
        for (int i = 0; i < 100; i++) { Box t; lock (s_lock) t = h.Tag; s += t.V; }
        return s;
    }

    static long Local(Holder h, Holder other)
    {
        var t = h.Tag;
        other.Tag = new Box(2);
        return t.V;
    }

    static int Main()
    {
        var th = new Thread(Worker);
        th.Start();
        long n = 0, sum = 0;
        while (!s_stop) { sum += Read(s_shared); n += 100; }
        th.Join();
        var mine = new Holder();
        Console.WriteLine((sum == n) + " " + Local(mine, new Holder()) + " " + Local(mine, mine) + " " + mine.Tag.V);
        return 0;
    }
}
