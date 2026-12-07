// live: 1
// (the hub a static holds: the rest is freed)
// B10 with threads (Plan.cs Kinds' Next borrows): the runtime's Retain(Borrow<object>(p)) and Release(Borrow<object>(p))
// on the paths two threads race through. Members of one cycle group that only other members refer to (no outside
// reference: a read that counts takes Rt.LoadRetainSlow under the group's lock) are read by both threads while each
// rewires the ring; Interlocked.Exchange and CompareExchange on members' fields take the arena slot's region (the
// result's count, Retain of a borrow, and a failed exchange's Release of one). Whatever the interleaving, no object is
// freed while in use and none is left once all is let go (counted by finalizers).
using System;
using System.Threading;

sealed class Ring
{
    public static int Live;
    public Ring? Next, Prev;
    public object? Box;
    public int Id;
    public Ring(int id) { Id = id; Interlocked.Increment(ref Live); }
    ~Ring() { Interlocked.Decrement(ref Live); }
}

static class Program
{
    static readonly Ring s_hub = new Ring(-1);

    static void Build(int n)
    {
        var first = new Ring(0);
        var last = first;
        for (int i = 1; i < n; i++) { var r = new Ring(i) { Prev = last }; last.Next = r; last = r; }
        last.Next = first; first.Prev = last;
        s_hub.Next = first;
    }

    static long Work(int t)
    {
        long ok = 0;
        for (int i = 0; i < 20000; i++)
        {
            // (reads of members only members hold: the slow path when the count says so)
            var a = s_hub.Next;
            var b = a?.Next?.Next;
            if (b != null && b.Prev != null) ok++;
            // (a rewire: b's neighbour taken out and put back, the ring a cycle throughout)
            if (b?.Next is { } c && c.Next is { } d && c != b && d != c)
            {
                if ((i & 3) == t) { b.Next = d; d.Prev = b; c.Next = c.Prev = null; b.Next = c; c.Prev = b; c.Next = d; d.Prev = c; }
            }
            // (the arena slot's exchanges: the result's count, and a failed exchange's release of its value)
            var mine = new Ring(10000 + t);
            var was = Interlocked.Exchange(ref a!.Box, mine);
            if (was is Ring w && w.Id >= 10000) ok++;
            var cur = Interlocked.CompareExchange(ref a.Box, new Ring(20000 + t), (i & 1) == 0 ? mine : null);
            if (cur != null) ok++;
        }
        return ok > 0 ? 1 : 0;
    }

    static void Main()
    {
        Build(16);
        var threads = new Thread[2];
        var results = new long[2];
        for (int t = 0; t < 2; t++) { int k = t; threads[t] = new Thread(() => results[k] = Work(k)); threads[t].Start(); }
        foreach (var th in threads) th.Join();
        // (the ring let go as one: its members' cycle, with what their boxes hold, and any member a race left out)
        s_hub.Next = null;
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(results[0] + results[1] + " " + Ring.Live);
    }
}
