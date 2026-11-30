// live: 3
// (what its statics and its lambdas' cache keep: the rest is freed)
// S3 round 2 (docs/MEMORY-IR.md 6.5, 6.8): in a program with threads the planner borrows a read through memory only when no
// other thread can write that memory (Borrows.cs: PathMayBeShared); the empty array a list starts with is one immortal object
// that every thread counts plainly; and the thread's last freed block of a size is kept for its next allocation (Rt.HotTable).
// This program has all three at once: a worker that keeps replacing the head of a chain a holder owns while the main thread
// walks it (the paths are shared: counted and locked), private chains walked by both threads (the paths are not: borrowed),
// lists that start empty on every thread, and objects made on one thread and let go on the other.
// escape: shared Holder, Link, Handed
// escape: local LocalChain, LocalLink
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Link { public int V; public Link? Next; }
sealed class Holder { public Link? Head; public int Swaps; }
sealed class Handed { public int V; public string Tag = ""; }
sealed class LocalLink { public int V; public LocalLink? Next; public string Tag = ""; }
sealed class LocalChain { public LocalLink? Head; public List<LocalLink> All = new(); }

static class P
{
    static readonly Holder s_holder = new();
    static readonly Queue<Handed> s_handed = new();
    static int s_stop;

    static Link Make(int v) => new Link { V = v, Next = new Link { V = v + 1 } };

    // the worker: swaps the shared chain over and over, makes private chains and lists, hands objects to the main thread
    static long Worker()
    {
        long sum = 0;
        var mine = new LocalChain();
        int i = 0;
        while (Volatile.Read(ref s_stop) == 0)
        {
            s_holder.Head = Make(i);
            Interlocked.Increment(ref s_holder.Swaps);
            var l = new LocalLink { V = i, Next = mine.Head, Tag = "w" + (i & 7) };
            mine.Head = l;
            mine.All.Add(l);
            if (mine.All.Count > 50)
            {
                for (var c = mine.Head; c != null; c = c.Next) sum += c.V & 3;
                mine.Head = null;
                mine.All.Clear();
            }
            var empty = new List<int>();
            sum += empty.Count;
            if ((i & 63) == 0) lock (s_handed) s_handed.Enqueue(new Handed { V = i, Tag = "h" });
            i++;
        }
        return sum + mine.All.Count;
    }

    static void Main()
    {
        long workerSum = 0;
        var worker = new Thread(() => workerSum = Worker());
        s_holder.Head = Make(0);
        worker.Start();

        // the main thread walks the shared chain (each node's second is its first plus one, whatever the worker swaps in),
        // and a private chain of its own, and lists that start empty
        int bad = 0;
        long walked = 0;
        var mine = new LocalChain();
        for (int i = 0; i < 20000; i++)
        {
            var h = s_holder.Head;
            if (h != null && h.Next != null && h.Next.V != h.V + 1) bad++;
            walked++;
            var l = new LocalLink { V = i, Next = mine.Head, Tag = "m" + (i & 7) };
            mine.Head = l;
            mine.All.Add(l);
            if (mine.All.Count > 100)
            {
                long s = 0;
                for (var c = mine.Head; c != null; c = c.Next) s += c.V & 1;
                walked += s;
                mine.Head = null;
                mine.All.Clear();
            }
            var empty = new List<int>();
            empty.Add(i);
            walked += empty.Count;
            Handed? got = null;
            lock (s_handed) if (s_handed.Count > 0) got = s_handed.Dequeue();
            if (got != null) walked += got.Tag.Length;
        }
        Volatile.Write(ref s_stop, 1);
        worker.Join();
        Console.WriteLine(bad + " " + (walked > 0) + " " + mine.All.Count);
        Console.WriteLine(workerSum >= 0);
    }
}
