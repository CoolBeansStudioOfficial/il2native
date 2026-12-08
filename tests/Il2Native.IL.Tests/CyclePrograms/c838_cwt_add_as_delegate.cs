// live: 0
// SHIFT-5.md 2.9 C2: an insertion method taken as a function (a delegate over the table's Add): the analysis does not count it
// as a site, so the table keeps its one hub (no pairs by key type). The value (Link) points back at its key; a direct Add of
// another value type (Mark) beside it. Every object is freed when let go.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

sealed class Thing : Tracked { public int Id; public Thing(int id) { Id = id; } }
sealed class Link : Tracked { public object Of; public Link(object of) { Of = of; } }
sealed class Mark : Tracked { public Thing Of; public Mark(Thing of) { Of = of; } }

static class P
{
    static readonly ConditionalWeakTable<object, object> s_table = new();

    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    static int Run(int n, Action<object, object> add)
    {
        var things = new List<Thing>();
        for (int i = 0; i < 6; i++) things.Add(new Thing(n * 10 + i));
        int sum = 0;
        for (int i = 0; i < things.Count; i++)
        {
            var t = things[i];
            if (i % 2 == 0) add(t, new Link(t)); else s_table.Add(t, new Mark(t));
        }
        foreach (var t in things)
            if (s_table.TryGetValue(t, out var v)) sum += v is Link l && l.Of == t ? 1 : v is Mark m && m.Of == t ? 2 : -100;
        return sum;
    }

    static void Main()
    {
        Action<object, object> add = s_table.Add;
        for (int p = 0; p < 3; p++)
        {
            int s = Run(p, add);
            Collect();
            Console.WriteLine($"phase {p}: {s}, live {Tracked.Live}");
        }
        Collect();
        Console.WriteLine("live " + Tracked.Live);
    }
}
