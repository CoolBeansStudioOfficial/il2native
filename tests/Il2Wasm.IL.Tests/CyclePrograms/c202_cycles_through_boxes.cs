// live: 0
// Cycles through boxed structs (docs/MEMORY-IR.md 5.1's box hubs): a struct with a reference, boxed into an object
// field, an object[] and a List<object>, whose reference leads back to the object holding the box; a box changed in
// place through an interface. Each group is let go and its finalizers must all have run once a collection has.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

interface ISettable { void Set(Node? n); Node? Get(); }
struct Ref : ISettable
{
    public Node? To; public int Weight;
    public void Set(Node? n) { To = n; }
    public Node? Get() => To;
}

class Node
{
    public static int Live, Made;
    public object? Tag;
    public object?[] Bag = new object?[2];
    public List<object> More = new();
    public Node() { Live++; Made++; }
    ~Node() { Live--; }
}

static class Program
{
    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Field() { var a = new Node(); a.Tag = new Ref { To = a, Weight = 1 }; return ((Ref)a.Tag).Weight; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Elements()
    {
        var a = new Node(); var b = new Node();
        a.Bag[0] = new Ref { To = b }; b.Bag[1] = new Ref { To = a, Weight = 2 };
        b.More.Add(new Ref { To = b });
        return ((Ref)((Ref)a.Bag[0]!).To!.Bag[1]!).Weight;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int InPlace()
    {
        var a = new Node(); var b = new Node();
        ISettable box = new Ref();
        a.Tag = box; box.Set(b); b.Tag = a;       // the box's reference set through the interface, in place
        return box.Get() == b ? 1 : 0;
    }

    static void Main()
    {
        Console.WriteLine("field " + Field());
        Console.WriteLine("elements " + Elements());
        Console.WriteLine("in place " + InPlace());
        Collect();
        Console.WriteLine($"made {Node.Made}, live {Node.Live}");
    }
}
