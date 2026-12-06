// live: 0
// B8 (SHIFT-5.md 2.9, C4): a delegate type that nothing combines has no invocation list (Delegate.WithList is the one store of
// _list, into a delegate of its receiver's type). A Worker holds a Func<int> over itself (a cycle through the delegate's target)
// and a Func<int, int> over a Counter; neither type is ever combined. Each round's workers are let go and freed with their group,
// while a long-lived Registry keeps its own handlers. The results are as .NET's.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Counter : Tracked { public int N; public int Add(int k) => N += k; }

sealed class Worker : Tracked
{
    public readonly int Id;
    public Func<int>? Self;
    public Func<int, int>? Step;
    public Worker? Next;
    public Worker(int id, Counter c) { Id = id; Self = Value; Step = c.Add; }
    int Value() => Id * 3 + (Next?.Id ?? 0);
}

sealed class Registry
{
    public readonly List<Func<int>> Handlers = new();
    public int Run() { int s = 0; foreach (var h in Handlers) s += h(); return s; }
}

static class Program
{
    static int Round(Registry reg, int r)
    {
        var c = new Counter();
        Worker? prev = null, first = null;
        int sum = 0;
        for (int i = 0; i < 7; i++)
        {
            var w = new Worker(r * 10 + i, c);
            if (prev != null) prev.Next = w; else first = w;
            prev = w;
        }
        prev!.Next = first;
        for (var w = first!; ; w = w.Next!) { sum += w.Self!() + w.Step!(w.Id); if (w.Next == first) break; }
        return sum + reg.Run();
    }

    static void Main()
    {
        var reg = new Registry();
        int k = 5;
        reg.Handlers.Add(() => k);
        reg.Handlers.Add(() => k * 2);
        long total = 0;
        for (int r = 0; r < 20; r++)
        {
            total += Round(reg, r);
            if (r % 5 == 4)
            {
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " live");
            }
        }
        Console.WriteLine(total);
    }
}
