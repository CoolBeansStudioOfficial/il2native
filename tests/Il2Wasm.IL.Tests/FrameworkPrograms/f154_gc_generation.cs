// GC.GetGeneration of objects through collections of each generation: new objects are generation 0; a collection promotes the survivors
// one generation (generation 2 stays); a collection of generation 0 leaves the generation 1 ones where they are. (A program that asks
// is compiled with the allocator recording each object's birth.)
using System;
using System.Runtime.CompilerServices;

sealed class Node { public Node? Next; public int Id; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Node Make(int id) => new() { Id = id, Next = new Node { Id = id + 1 } };

    static string Gens(Node n) => GC.GetGeneration(n) + "/" + GC.GetGeneration(n.Next!);

    static void Main()
    {
        GC.Collect();
        var young = Make(5);
        Console.WriteLine("new " + Gens(young));
        GC.Collect(0);
        Console.WriteLine("after collect(0) " + Gens(young));
        GC.Collect(0);
        Console.WriteLine("after collect(0) again " + Gens(young));
        var newer = Make(7);
        Console.WriteLine("newer " + Gens(newer) + " older " + Gens(young));
        GC.Collect(1);
        Console.WriteLine("after collect(1) newer " + Gens(newer) + " older " + Gens(young));
        GC.Collect();
        Console.WriteLine("after full newer " + Gens(newer) + " older " + Gens(young));
        var fresh = Make(9);
        Console.WriteLine("fresh " + Gens(fresh));
        GC.Collect(2);
        Console.WriteLine("fresh after full " + Gens(fresh));
        GC.Collect(0);
        Console.WriteLine("fresh after full and 0 " + Gens(fresh));
        var big = new byte[100000];
        Console.WriteLine("big " + GC.GetGeneration(big));
        var wr = new WeakReference(newer);
        Console.WriteLine("weak " + GC.GetGeneration(wr));
        GC.KeepAlive(newer);
    }
}
