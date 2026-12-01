// live: 0
// One type for the long-lived registry and for the rounds' objects: they share a cycle group by type, and are told apart only by where they are
// made. Each round is a cycle (a <-> b) whose head points at the registry (an object-typed field: the registry holds the last round back
// through the same field). The registry is let go at the end: every object is gone, those of the rounds as they are replaced and the registry
// last. Memory/Groups.cs, the site-sensitive hubs: a store between objects of different sites is a counted reference, not a link.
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
        a.Tag = s_registry;
        b.Tag = new object[] { a, s_registry };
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
