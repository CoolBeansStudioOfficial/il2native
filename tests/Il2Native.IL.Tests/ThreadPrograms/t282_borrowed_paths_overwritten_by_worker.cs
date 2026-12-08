// live: 37
// (what its statics and its lambdas' cache keep: the rest is freed)
// S3 round 2 (Borrows PathMayBeShared): a path read through memory another thread can write must stay counted. A worker
// overwrites (1) a field of an object the main thread made and handed over in a closure, (2) the elements of a static array,
// (3) a field two steps down a static, while the main thread reads through each path. Each inner object's V is its outer's
// plus one; a borrowed read of a replaced object would see freed memory (garbage V, or a crash).
// escape: shared Box, Inner, Cell
using System;
using System.Threading;

sealed class Inner { public int V; public Inner? Next; }
sealed class Box { public Inner? Item; public Box? Sub; }
sealed class Cell { public Inner? It; }

static class P
{
    static readonly Cell[] s_cells = new Cell[8];
    static readonly Box s_root = new Box { Sub = new Box() };
    static int s_stop;

    static Inner Make(int v) => new Inner { V = v, Next = new Inner { V = v + 1, Next = new Inner { V = v + 2 } } };

    static void Main()
    {
        for (int i = 0; i < s_cells.Length; i++) s_cells[i] = new Cell { It = Make(i) };
        s_root.Sub!.Item = Make(0);
        var mine = new Box { Item = Make(0) };
        var worker = new Thread(() =>
        {
            int k = 0;
            while (Volatile.Read(ref s_stop) == 0)
            {
                mine.Item = Make(k);
                s_cells[k & 7].It = Make(k);
                s_root.Sub!.Item = Make(k);
                k++;
            }
        });
        worker.Start();
        int bad = 0;
        long seen = 0;
        for (int i = 0; i < 30000; i++)
        {
            var a = mine.Item!;
            if (a.Next!.V != a.V + 1 || a.Next.Next!.V != a.V + 2) bad++;
            var c = s_cells[i & 7].It!;
            if (c.Next!.V != c.V + 1 || c.Next.Next!.V != c.V + 2) bad++;
            var r = s_root.Sub!.Item!;
            if (r.Next!.V != r.V + 1 || r.Next.Next!.V != r.V + 2) bad++;
            // (read again straight through, with no local: the path itself)
            if (mine.Item!.Next!.V - mine.Item.V != 1 && mine.Item.Next.V < 0) bad++;
            seen++;
        }
        Volatile.Write(ref s_stop, 1);
        worker.Join();
        Console.WriteLine(bad + " " + seen);
    }
}
