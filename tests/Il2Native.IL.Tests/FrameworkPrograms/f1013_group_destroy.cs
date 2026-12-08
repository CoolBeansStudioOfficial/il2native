// Members of a live cycle group that lose their last reference (Boundary/Runtime.cs ArenaDestroyFrom, ArenaDestroyPlain):
// each dying member's linked references are read by its slot bits, every slot, and its block goes back on its page's
// free list. Here a ring of nodes kept by a static, each node holding the next in its first slot and a child node in its
// second; each child holds nodes of its own in all three slots. The children are cut off (each with what it holds),
// then objects of the same size are made and read, and weak references say every cut node went.
// IL2NATIVE_NO_DESTROY_BY_BITS=1, IL2NATIVE_NO_FREE_LIST=1: the same output.
// IL2NATIVE_DESTROY_BY_BITS_BREAK=1 (only the first slot read) leaves what the children held in their later slots: the
// weak references and the exit check find them.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class GNode
{
    public GNode? Next;
    public GNode? Child;
    public GNode? Other;
    public int V;
}

static class Program
{
    static readonly List<GNode> s_rings = new();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static List<WeakReference> Ring(int n, int salt)
    {
        var weak = new List<WeakReference>();
        var first = new GNode { V = salt };
        var cur = first;
        for (int i = 1; i <= n; i++)
        {
            var c = new GNode { V = 1000 + i };
            c.Next = new GNode { V = 2000 + i };
            c.Child = new GNode { V = 3000 + i };
            c.Other = new GNode { V = 4000 + i };
            cur.Child = c;
            weak.Add(new WeakReference(c));
            weak.Add(new WeakReference(c.Next));
            weak.Add(new WeakReference(c.Child));
            weak.Add(new WeakReference(c.Other));
            var next = i == n ? first : new GNode { V = salt + i };
            cur.Next = next;
            cur = next;
        }
        s_rings.Add(first);
        long sum = 0;
        var p = first;
        do { var k = p.Child!; sum += p.V + k.V + k.Next!.V + k.Child!.V + k.Other!.V; p = p.Next!; } while (p != first);
        Console.WriteLine("ring " + n + " sum " + sum);
        // (the children cut off: each dies with the three it holds)
        p = first;
        do { p.Child = null; p = p.Next!; } while (p != first);
        return weak;
    }

    static int Main(string[] args)
    {
        for (int round = 0; round < 3; round++)
        {
            var weak = Ring(8 + args.Length, round * 100);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            int alive = 0;
            foreach (var w in weak) if (w.IsAlive) alive++;
            var fresh = new GNode[12];
            for (int i = 0; i < fresh.Length; i++) fresh[i] = new GNode { V = i * 7 + round };
            long check = 0;
            foreach (var f in fresh) check += f.V;
            Console.WriteLine("round " + round + ": weak still set " + alive + ", fresh sum " + check);
        }
        return 0;
    }
}
