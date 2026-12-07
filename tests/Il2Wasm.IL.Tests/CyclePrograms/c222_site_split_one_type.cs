// live: 0
// One type for the long-lived registry and for the rounds' objects: they share a cycle group by type (Node.Link and Node.Tag can close a
// cycle between any two Nodes), and are told apart only by where they are made. Each round is a cycle (a <-> b, and an array that holds a), and
// the registry holds the latest round's head through an object-typed field; nothing in a round points back at the registry. As the registry
// moves on, the earlier rounds are garbage at once: Live is 3 after the loop (the registry and the last round's two), as in .NET.
// Memory/Groups.cs, the allocation sites' graph: the store registry.Tag = a closes no cycle, a counted reference, not a link into the
// registry's arena.
using System;

class Node
{
    public object Tag;
    public Node Link;
    public int Id;
    static int s_live;
    public static int Live => s_live;
    public Node() { System.Threading.Interlocked.Increment(ref s_live); }
    ~Node() { System.Threading.Interlocked.Decrement(ref s_live); }
}

static class P
{
    static Node s_registry = new Node { Id = -1 };

    static void Round(int i)
    {
        var a = new Node { Id = i };
        var b = new Node { Id = -i };
        a.Link = b; b.Link = a;
        b.Tag = new object[] { a };
        s_registry.Tag = a;
    }

    static void Main()
    {
        for (int i = 1; i <= 30; i++) Round(i);
        // the last round is held by the registry only
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Node.Live);
        s_registry.Tag = null;
        s_registry = null;
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Node.Live);
    }
}
