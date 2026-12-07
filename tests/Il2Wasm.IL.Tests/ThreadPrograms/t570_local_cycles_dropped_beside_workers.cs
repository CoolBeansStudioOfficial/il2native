// live: 0
// Shift 2, arena 4b step 4: the main thread makes and drops parent-linked trees (a node's children in an array, each child's
// Parent back to it) while three workers run on chains of another class handed through a static. Node's objects are the main
// thread's alone, so its stores are lowered as local (Lower/LocalGroups.cs: no lock, Rt.ArenaLinkLocal): new nodes stored into
// new ones (Fresh), into the root the code owns (Owned), into an older node (Link), children overwritten (the old one's inside
// reference cut), a subtree moved under another parent, and whole trees dropped. The workers' Link objects take real locks.
// escape: local Node
// escape: shared Link
// groups: local Node
// groups: shared Link
using System;
using System.Threading;

sealed class Node
{
    public Node? Parent;
    public Node?[] Kids = new Node?[3];
    public Node? Next;
    public int V;
}

sealed class Link
{
    public Link? Prev;
    public Link? Next;
    public int V;
}

static class Program
{
    static Link? s_handed;
    static readonly object s_gate = new();
    static long s_workerSum;

    static Node Grow(int seed, int depth)
    {
        var root = new Node { V = seed };
        var level = new Node[] { root };
        for (int d = 0; d < depth; d++)
        {
            var next = new Node[level.Length * 3];
            for (int i = 0; i < level.Length; i++)
                for (int k = 0; k < 3; k++)
                {
                    var c = new Node { V = seed + d * 100 + i * 3 + k };
                    c.Parent = level[i];
                    level[i].Kids[k] = c;
                    next[i * 3 + k] = c;
                }
            level = next;
        }
        // a ring through the last level: Next links between siblings of different parents
        for (int i = 0; i < level.Length; i++) level[i].Next = level[(i + 1) % level.Length];
        return root;
    }

    static long Sum(Node? n, int depth)
    {
        if (n == null || depth > 8) return 0;
        long s = n.V + (n.Parent?.V ?? 0);
        foreach (var k in n.Kids) s += Sum(k, depth + 1);
        return s;
    }

    static long Churn(int seed)
    {
        var root = Grow(seed, 3);
        long s = Sum(root, 0);
        // overwrite children: the old ones (and what hangs below) go
        root.Kids[0]!.Kids[1] = new Node { V = -1, Parent = root.Kids[0] };
        root.Kids[2] = null;
        // move a subtree under another parent
        var moved = root.Kids[1]!.Kids[0]!;
        root.Kids[1]!.Kids[0] = null;
        moved.Parent = root.Kids[0];
        root.Kids[0]!.Kids[2] = moved;
        s += Sum(root, 0);
        // a fresh root over the old one, then the old tree dropped with its ring
        var top = new Node { V = 7 };
        top.Kids[0] = root;
        root.Parent = top;
        s += Sum(top, 0);
        return s;
    }

    static void Work(int id)
    {
        long sum = 0;
        for (int r = 0; r < 200; r++)
        {
            var a = new Link { V = id * 1000 + r };
            var b = new Link { V = r, Prev = a };
            a.Next = b;
            b.Next = a;
            lock (s_gate)
            {
                var old = s_handed;
                if (old != null) sum += old.V + (old.Next?.V ?? 0);
                s_handed = r % 2 == 0 ? a : b;
            }
        }
        lock (s_gate) s_workerSum += sum >= 0 ? 1 : 0;
    }

    static void Main()
    {
        var workers = new Thread[3];
        for (int i = 0; i < workers.Length; i++) { int id = i + 1; workers[i] = new Thread(() => Work(id)); workers[i].Start(); }
        long mine = 0;
        for (int r = 0; r < 150; r++) mine += Churn(r);
        foreach (var w in workers) w.Join();
        lock (s_gate) s_handed = null;
        Console.WriteLine(mine + " " + s_workerSum);
    }
}
