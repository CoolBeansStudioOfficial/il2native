// GC.GetGeneration of objects through collections of each generation. Only relations that hold wherever an allocation-driven collection
// happens to fire are printed: a collection never lowers a generation, a collection of generation g leaves nothing above g promoted by
// it, a full collection leaves a live object in generation 2, a large array is born in generation 2. (A program that asks is compiled with
// the allocator recording each object's birth.)
using System;
using System.Runtime.CompilerServices;

sealed class Node { public Node? Next; public int Id; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Node Make(int id) => new() { Id = id, Next = new Node { Id = id + 1 } };

    static int G(Node n) => GC.GetGeneration(n);

    static void Main()
    {
        GC.Collect();
        var young = Make(5);
        int y0 = G(young);
        Console.WriteLine("new at most 1 " + (y0 <= 1) + " child " + (GC.GetGeneration(young.Next!) <= 1));
        GC.Collect(0);
        int y1 = G(young);
        Console.WriteLine("after collect(0) not lower " + (y1 >= y0) + " at most 1 " + (y1 <= 1));
        GC.Collect(1);
        int y2 = G(young);
        Console.WriteLine("after collect(1) not lower " + (y2 >= y1));
        var newer = Make(7);
        int n0 = G(newer);
        Console.WriteLine("newer at most 1 " + (n0 <= 1) + " older not lower " + (G(young) >= y2));
        GC.Collect(1);
        Console.WriteLine("after collect(1) newer not lower " + (G(newer) >= n0));
        GC.Collect();
        Console.WriteLine("after full newer at least 1 " + (G(newer) >= 1 && GC.GetGeneration(newer.Next!) >= 1) + " older at least 1 " + (G(young) >= 1 && GC.GetGeneration(young.Next!) >= 1));
        var fresh = Make(9);
        Console.WriteLine("fresh at most 1 " + (G(fresh) <= 1));
        GC.Collect(2);
        int f1 = G(fresh);
        Console.WriteLine("fresh after full at least 1 " + (f1 >= 1));
        GC.Collect(0);
        Console.WriteLine("fresh after full and 0 not lower " + (G(fresh) >= f1));
        var big = new byte[100000];
        Console.WriteLine("big " + GC.GetGeneration(big));
        var wr = new WeakReference(newer);
        Console.WriteLine("weak at most 2 " + (GC.GetGeneration(wr) <= 2));
        GC.KeepAlive(newer);
    }
}
