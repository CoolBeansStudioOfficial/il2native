// live: 0
// Two pseudo-types of one delegate type on two different cycles (docs/design/SHIFT-5.md 2.2a, section 8: the groups union every
// capable component that holds a node of one delegate type, since every delegate of it carries its type id): Func<int> over a
// Node, which points at its neighbour and holds its delegate, and Func<int> over a Ring member, which does the same in a ring of
// its own. Both kinds are freed each round; their delegates and the cycles through them are as .NET's.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Node : Tracked
{
    public readonly int V;
    public Node? Next;
    public Func<int>? Get;
    public Node(int v) { V = v; Get = () => V + (Next?.V ?? 0); }
}

sealed class Ring : Tracked
{
    public readonly string Name;
    public Ring? Right;
    public Func<int>? Len;
    public Ring(string name) { Name = name; Len = () => Name.Length + (Right?.Name.Length ?? 0); }
}

static class Program
{
    static int Round(int r)
    {
        Node? first = null, last = null;
        for (int i = 0; i < 10; i++) { var n = new Node(r + i); if (last != null) last.Next = n; else first = n; last = n; }
        last!.Next = first;
        var rings = new List<Ring>();
        for (int i = 0; i < 6; i++) rings.Add(new Ring("r" + new string('x', i)));
        for (int i = 0; i < rings.Count; i++) rings[i].Right = rings[(i + 1) % rings.Count];
        var all = new List<Func<int>>();
        for (var n = first; ; n = n.Next!) { all.Add(n!.Get!); if (n.Next == first) break; }
        foreach (var g in rings) all.Add(g.Len!);
        int sum = 0;
        foreach (var f in all) sum += f();
        return sum;
    }

    static void Main()
    {
        long total = 0;
        for (int r = 0; r < 40; r++)
        {
            total += Round(r);
            if (r % 10 == 9)
            {
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " live");
            }
        }
        Console.WriteLine(total);
    }
}
