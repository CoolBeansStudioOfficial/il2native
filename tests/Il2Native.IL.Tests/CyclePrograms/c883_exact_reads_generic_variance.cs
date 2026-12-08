// live: 0
// B9a: variance in the element type. An exact IEnumerable<Node>[] is filled through its view as IEnumerable<object>[]
// (covariant IEnumerable<out T>) and read through the exact array; the read closes the cycle Holder -> Bag -> Holder. The
// view is a type the element casts to (the cast test knows variance), so its stores reach the exact read.
using System;
using System.Collections;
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

sealed class Node : Tracked { public readonly int Id; public Node(int id) { Id = id; } }
sealed class Bag : Tracked, IEnumerable<Node>
{
    readonly List<Node> _items = new();
    public Holder? H;
    public void Add(Node n) => _items.Add(n);
    public IEnumerator<Node> GetEnumerator() => _items.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

static class Program
{
    static void Store(IEnumerable<object>[] view, int i, IEnumerable<object> v) => view[i] = v;

    static int Round(int r)
    {
        var h = new Holder { Tag = r };
        var shelf = new IEnumerable<Node>[1];
        var b = new Bag { H = h };
        b.Add(new Node(r));
        Store(shelf, 0, b);
        h.Slot = shelf[0];
        int sum = 0;
        foreach (var n in (IEnumerable<Node>)h.Slot) sum += n.Id;
        return sum;
    }

    static void Main()
    {
        long total = 0;
        for (int r = 0; r < 40; r++) total += Round(r);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(total);
    }
}
