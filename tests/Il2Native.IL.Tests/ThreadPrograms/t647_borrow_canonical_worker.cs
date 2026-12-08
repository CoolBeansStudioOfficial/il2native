// live: 0
// Shift 3, Borrows' token proof in shared canonical code (Memory/Borrows.cs, Analyzer.ContainersLocal): a generic worker
// made at run time (MakeGenericType over two reference types), so its code is the shared __Canon form, run on two threads
// by reflection. Each run reads the elements of an array of its own, but the canonical method's node sets are not shown to
// cover every instantiation it runs for, so the proof keeps today's type-level answer there. The sums do not depend on the
// interleaving.
using System;
using System.Threading;

sealed class Apple { public int V; }
sealed class Pear { public int V; }

sealed class Worker<T> where T : class
{
    public long Run(object seed)
    {
        var items = new T[32];
        for (int i = 0; i < items.Length; i++) items[i] = (T)seed;
        long sum = 0;
        for (int round = 0; round < 200; round++)
            for (int i = 0; i < items.Length; i++)
            {
                T x = items[i];
                if (x != null) sum += i + round;
            }
        return sum + typeof(T).Name.Length;
    }
}

static class Program
{
    static void Main()
    {
        var kinds = new[] { typeof(Apple), typeof(Pear) };
        var seeds = new object[] { new Apple { V = 1 }, new Pear { V = 2 } };
        var r = new long[2];
        var ts = new Thread[2];
        for (int k = 0; k < 2; k++)
        {
            int me = k;
            var w = Activator.CreateInstance(typeof(Worker<>).MakeGenericType(kinds[k]))!;
            var run = w.GetType().GetMethod("Run")!;
            ts[k] = new Thread(() => r[me] = (long)run.Invoke(w, new[] { seeds[me] })!);
            ts[k].Start();
        }
        foreach (var t in ts) t.Join();
        Console.WriteLine("sums " + string.Join(" ", r));
    }
}
