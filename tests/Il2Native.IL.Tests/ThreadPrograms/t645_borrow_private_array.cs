// live: 0
// Shift 3, Borrows' thread proof by the container's tokens (Memory/Borrows.cs, Analyzer.ContainersLocal): each worker
// fills a string[] of its own and reads its elements in a loop. The element type, string, is shared type-wide (CoreLib's
// number formatting keeps a static string[]), so the type-level proof made every element load count; the worker's array
// has a Local token, so its element loads may borrow (no other thread writes its slots). The sums do not depend on the
// interleaving.
using System;
using System.Threading;

static class Program
{
    static long Work(int seed)
    {
        var words = new string[64];
        for (int i = 0; i < words.Length; i++) words[i] = (seed * 1000 + i * 7).ToString();
        long sum = 0;
        for (int round = 0; round < 200; round++)
            for (int i = 0; i < words.Length; i++)
            {
                string w = words[i];
                sum += w.Length + w[0] + (w.Length > 1 ? w[w.Length - 1] : 0);
            }
        return sum;
    }

    static void Main()
    {
        var results = new long[3];
        var threads = new Thread[3];
        for (int t = 0; t < threads.Length; t++)
        {
            int me = t;
            threads[t] = new Thread(() => results[me] = Work(me + 1));
            threads[t].Start();
        }
        foreach (var t in threads) t.Join();
        Console.WriteLine("sums " + string.Join(" ", results) + " main " + Work(9));
    }
}
