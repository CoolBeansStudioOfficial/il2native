// live: 0
// EXPECTED TO FAIL (on record): the ring through elements 2 and 3 is not freed while the program runs (Fin 0, .NET 150). Node is on
// no cycle-capable component: TypeSets does not give Four.E the types stored through the address of an element (the address of
// Slots escapes, not the one of its field E), so the graph has no edge from Four to Node. The leaf walkers (ReferenceLeaves) now
// see all four elements.
// A cycle that goes through element 2 (and 3) of an [InlineArray] field: the struct has one declared field and four
// elements, and the group visitor, the slot test and the clearing must see all four (not only the first).
using System;
using System.Runtime.CompilerServices;

[InlineArray(4)] struct Four { public Node E; }

sealed class Node
{
    public static int Fin;
    public Four Slots;
    public int Id;
    public Node(int id) { Id = id; }
    ~Node() { Fin++; }
}

static class Program
{
    static void Ring(int i)
    {
        var a = new Node(i); var b = new Node(i + 1); var c = new Node(i + 2);
        a.Slots[2] = b; b.Slots[3] = c; c.Slots[2] = a;          // a ring through elements 2 and 3
        b.Slots[1] = b;                                           // and one through itself, element 1
    }

    static void Main()
    {
        for (int i = 0; i < 50; i++) Ring(i * 3);
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine(Node.Fin);
    }
}
