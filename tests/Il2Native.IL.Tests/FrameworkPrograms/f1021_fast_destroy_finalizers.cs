// A member of a live cycle group that loses its last reference is destroyed the fast way (Boundary/Runtime.cs
// ArenaDestroyPlain) only when no member of its group has a finalizer; otherwise ArenaDestroyFrom's own passes run the
// finalizers. Here a ring of nodes kept by a static, each holding a child whose type has a finalizer; the children are
// cut off and the finalizers counted.
// IL2NATIVE_NO_FAST_DESTROY=1: the same output.
// IL2NATIVE_FAST_DESTROY_BREAK=1 (the fast way taken in a group with finalizers too) runs no finalizer.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class FNode
{
    public FNode? Next;
    public FNode? Child;
    public int V;
}

sealed class Fin : FNode
{
    public static int s_done;
    public static long s_sum;
    ~Fin() { s_done++; s_sum += V; }
}

static class Program
{
    static readonly List<FNode> s_rings = new();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Ring(int n, int salt)
    {
        var first = new FNode { V = salt };
        var cur = first;
        for (int i = 1; i <= n; i++)
        {
            cur.Child = new Fin { V = 1000 + i, Child = new FNode { V = 2000 + i } };
            var next = i == n ? first : new FNode { V = salt + i };
            cur.Next = next;
            cur = next;
        }
        s_rings.Add(first);
        long sum = 0;
        var p = first;
        do { sum += p.V + p.Child!.V + p.Child.Child!.V; p = p.Next!; } while (p != first);
        Console.WriteLine("ring " + n + " sum " + sum);
        p = first;
        do { p.Child = null; p = p.Next!; } while (p != first);
    }

    static int Main(string[] args)
    {
        for (int round = 0; round < 3; round++)
        {
            Ring(6 + args.Length, round * 100);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Console.WriteLine("round " + round + ": finalized " + Fin.s_done + ", sum " + Fin.s_sum);
        }
        return 0;
    }
}
