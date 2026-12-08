// The destruction's dispatch (Lower/DestroyDepth.cs): a sealed class whose field holds its own type is destroyed by a loop
// down that field (the sealed tail); a class that is not sealed is not, since its field may hold a derived object whose own
// fields must go too (a chain of Links with FatLinks in it: each FatLink's Tracked is freed with it, which the exit check and
// the weak references see). A long chain of a class that is not sealed (no tail loop) nests one destruction in the next and
// is let go without running out of stack (the depth count and its queue). Classes of different shapes each get their own
// case: a Pair's two strings and a Trio's three objects are each let go.
// IL2NATIVE_DESTROY_SWITCH_BREAK=1 (every class without a finalizer a leaf, its nesting uncounted) runs out of stack, and
// IL2NATIVE_DESTROY_CASES_BREAK=1 (every case body taken as the first's) loses objects.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Tracked { public int K; public Tracked(int k) { K = k; } }
class Link { public Link? Next; public int V; }
sealed class FatLink : Link { public Tracked T; public string S; public FatLink(int k) { T = new Tracked(k); S = "fat" + k; } }
sealed class Cell { public Cell? Next; public string Name = "cell"; }
sealed class Pair { public string A = "a" + Environment.TickCount % 1; public string B = "b"; }
sealed class Trio { public object X = new Tracked(1); public object Y = new int[3]; public object Z = new List<int> { 1 }; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static (Link head, List<WeakReference> weak) Chain(int n)
    {
        var weak = new List<WeakReference>();
        Link head = new Link { V = 0 };
        var cur = head;
        for (int i = 1; i < n; i++)
        {
            Link next = i % 3 == 0 ? new FatLink(i) : new Link();
            next.V = i;
            if (next is FatLink f && i < 30) weak.Add(new WeakReference(f.T));
            cur.Next = next;
            cur = next;
        }
        return (head, weak);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Walk(Link? l) { long s = 0; for (; l != null; l = l.Next) s += l.V + (l is FatLink f ? f.T.K : 0); return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Alive(List<WeakReference> w) { int n = 0; foreach (var x in w) if (x.IsAlive) n++; return n; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Cell Cells(int n) { var c = new Cell(); for (int i = 0; i < n; i++) c = new Cell { Next = c, Name = "c" + i }; return c; }

    static int Main()
    {
        var (head, weak) = Chain(60);
        Console.WriteLine($"short alive {Alive(weak)} {Walk(head)}");
        head = null!;
        GC.Collect();
        Console.WriteLine($"short gone, alive {Alive(weak)}");
        var (deep, _) = Chain(200000);
        Console.WriteLine($"deep {Walk(deep)}");
        deep = null!;
        var cells = Cells(100000);
        Console.WriteLine($"cells {cells.Name}");
        cells = null!;
        var pairs = new List<Pair>();
        for (int i = 0; i < 4; i++) pairs.Add(new Pair());
        var trios = new List<Trio>();
        for (int i = 0; i < 4; i++) trios.Add(new Trio());
        Console.WriteLine($"pairs {pairs[0].A}{pairs[3].B} trios {((List<int>)trios[2].Z).Count}");
        pairs.Clear(); trios.Clear();
        return 0;
    }
}
