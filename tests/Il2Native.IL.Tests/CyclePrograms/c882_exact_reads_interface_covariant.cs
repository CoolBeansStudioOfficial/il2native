// live: 0
// B9a: array covariance through an interface. An exact Node[] is filled through its views as IComparable[] and object[]
// (covariant stores, checked at run time) and read through the exact Node[]; the read closes the cycle Holder -> Node ->
// Holder. The views are types Node casts to, by the type system's own cast test, so the exact read keeps both stores.
using System;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

// (the cycle closes only through the element read: Holder.Slot takes what the read gives, a Node, whose H is the holder;
// if the read missed the write path, Holder.Slot would hold no Node, the cycle would be in no group, and it would leak)
sealed class Holder : Tracked { public object? Slot; public int Tag; }

sealed class Node : Tracked, IComparable
{
    public readonly int Id;
    public Holder? H;
    public Node(int id) { Id = id; }
    public int CompareTo(object? o) => o is Node n ? Id.CompareTo(n.Id) : 1;
}
sealed class Word : Tracked, IComparable
{
    public readonly string S;
    public Word(string s) { S = s; }
    public int CompareTo(object? o) => o is Word w ? string.CompareOrdinal(S, w.S) : -1;
}

static class Program
{
    static void ByInterface(IComparable[] view, int i, IComparable v) => view[i] = v;
    static void ByObject(object[] view, int i, object v) => view[i] = v;

    static object Read(Node[] exact, int i) => exact[i];

    static int Round(int r)
    {
        var h = new Holder { Tag = r };
        var g = new Holder { Tag = -r };
        var nodes = new Node[2];
        ByInterface(nodes, 0, new Node(r) { H = h });
        ByObject(nodes, 1, new Node(r + 1) { H = g });
        var words = new Word[2];
        ByInterface(words, 0, new Word("w" + r));
        ByInterface(words, 1, new Word("v" + r));
        Array.Sort(words);
        h.Slot = Read(nodes, 0);
        g.Slot = Read(nodes, 1);
        return ((Node)h.Slot).Id + ((Node)g.Slot).CompareTo(h.Slot) + words[0].S.Length;
    }

    static void Main()
    {
        long total = 0;
        for (int r = 0; r < 40; r++) total += Round(r);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(total);
    }
}
