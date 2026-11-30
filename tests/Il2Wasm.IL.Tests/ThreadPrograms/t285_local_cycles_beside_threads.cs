// live: 0
// S3 round 3, step 3: parent-linked chains (cycle-capable objects) that stay on the thread that made them, the main thread's and the
// worker's. No object of the type can be reached by two threads, so its groups need no locks: they take the sentinel stripe and a
// member's first and last outside reference take the paths a program without threads does (Rt.GroupLocalType, GroupLocks.cs LocalStripe).
// escape: local Node
// groups: local Node
using System;
using System.Threading;

sealed class Node
{
    public Node? Parent;
    public Node? Child;
    public int V;
}

static class Program
{
    static long Build(int seed, int length)
    {
        var root = new Node { V = seed };
        var cur = root;
        for (int i = 0; i < length; i++)
        {
            var n = new Node { V = i + seed, Parent = cur };
            cur.Child = n;
            cur = n;
        }
        long sum = 0;
        for (var p = cur; p != null; p = p.Parent) sum += p.V;
        for (var c = root; c != null; c = c.Child) sum += c.V;
        return sum;
    }

    static void Main()
    {
        long a = 0, b = 0;
        var t = new Thread(() => { for (int i = 0; i < 300; i++) b += Build(2, 100 + i % 7); });
        t.Start();
        for (int i = 0; i < 300; i++) a += Build(1, 90 + i % 5);
        t.Join();
        Console.WriteLine(a + " " + b);
    }
}
