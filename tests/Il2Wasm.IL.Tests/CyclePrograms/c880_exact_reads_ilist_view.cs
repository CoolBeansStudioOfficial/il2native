// live: 0
// B9a (SHIFT-5.md 2.9): an element read through a receiver whose exact type is object[] reads what such an array's elements
// can be, not the covariant join with every narrower array type. The array is filled only through an IList<object> view
// (set_Item through SZArrayHelper, shared generic code), and that read closes the cycle Holder -> Node -> Holder: the write
// path must reach the exact read. A narrower Leaf[] beside it gives the covariant join something to drop.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

// (the cycle closes only through the element read: Holder.Slot takes what the read gives, a Node, whose H is the holder;
// if the read missed the write path, Holder.Slot would hold no Node, the cycle would be in no group, and it would leak)
sealed class Holder : Tracked { public object? Slot; public int Tag; }

sealed class Leaf : Tracked { public int V; public Leaf(int v) { V = v; } }
sealed class Node : Tracked { public readonly int Id; public Holder? H; public Node(int id) { Id = id; } }

static class Program
{
    static void Put(IList<object> view, int i, object v) => view[i] = v;

    static int Round(int r)
    {
        var h = new Holder { Tag = r };
        var arr = new object[2];
        Put(arr, 0, new Node(r) { H = h });
        Put(arr, 1, new Leaf(r));
        var leaves = new Leaf[1];
        leaves[0] = new Leaf(r);
        h.Slot = arr[0];
        return ((Node)h.Slot).Id + leaves[0].V + ((Leaf)arr[1]).V;
    }

    static void Main()
    {
        long total = 0;
        for (int r = 0; r < 40; r++) total += Round(r);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(total);
    }
}
