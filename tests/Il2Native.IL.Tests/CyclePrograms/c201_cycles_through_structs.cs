// Cycles through references inside structs (docs/MEMORY-IR.md 5.1's struct-in-slot hubs): a struct field of a class,
// an array of structs, a dictionary's entries (an array of structs that grows and is cleared), a struct copied over
// another, and default(T) over one. Each group is let go and its finalizers must all have run once a collection has.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

struct Link { public Node? To; public int Weight; }
struct Pair { public Link A; public Link B; }

class Node
{
    public static int Live, Made;
    public readonly string Name;
    public Link Next;
    public Pair Both;
    public Link[] Out = new Link[2];
    public Dictionary<int, Node> ById = new();
    public Node(string n) { Name = n; Live++; Made++; }
    ~Node() { Live--; }
}

static class Program
{
    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Field()
    {
        var a = new Node("a"); var b = new Node("b");
        a.Next.To = b; b.Next = new Link { To = a, Weight = 2 };
        return a.Next.To!.Next.Weight;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Nested()
    {
        var a = new Node("a"); var b = new Node("b");
        a.Both.B.To = b; b.Both = new Pair { A = new Link { To = a } };
        var copy = a.Both; a.Both = default;           // copied out, then cleared
        b.Both.B = copy.B;                              // and stored again elsewhere: b refers to itself
        return b.Both.B.To == b ? 1 : 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Elements()
    {
        var a = new Node("a"); var b = new Node("b"); var c = new Node("c");
        a.Out[0].To = b; b.Out[1] = new Link { To = c, Weight = 3 }; c.Out[0].To = a;
        var bigger = new Link[4];
        Array.Copy(a.Out, bigger, 2);                   // an array of structs copied
        a.Out = bigger;
        Array.Clear(b.Out, 0, 1);
        Array.Resize(ref c.Out, 8);
        return a.Out[0].To!.Out[1].Weight;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Dictionary()
    {
        var root = new Node("root");
        for (int i = 0; i < 40; i++) { var n = new Node("n" + i); root.ById[i] = n; n.ById[-1] = root; }
        for (int i = 0; i < 40; i += 3) root.ById.Remove(i);
        int k = root.ById.Count;
        root.ById.Clear();
        for (int i = 0; i < 5; i++) { var n = new Node("m" + i); root.ById[i] = n; n.ById[0] = root; }
        return k;
    }

    static void Main()
    {
        Console.WriteLine("field " + Field());
        Console.WriteLine("nested " + Nested());
        Console.WriteLine("elements " + Elements());
        Console.WriteLine("dictionary " + Dictionary());
        Collect();
        Console.WriteLine($"made {Node.Made}, live {Node.Live}");
    }
}
