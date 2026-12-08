// live: 0
// Address sites (shift 2, Memory/AddressSites.cs): a generic struct's method (Cell<T>.Set, not inlined) for two reference type
// arguments, each called on a local (a frame) and on a heap field of a different holder, where the stored value refers back
// to its holder (a cycle each). The calls are keyed by the method they name, as the type sets' address parameters are, so a
// shared body's callers are the calls that name it. IL2NATIVE_ADDRESS_SITES_BREAK=1: the cycles leak.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

struct Cell<T> where T : class
{
    public T V;
    public int Sets;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Set(T v) { V = v; Sets++; }
}

sealed class A : Tracked { public HolderA Owner; public int Id; }
sealed class B : Tracked { public HolderB Owner; public string Tag = ""; }
sealed class HolderA : Tracked { public Cell<A> C; public int Id; }
sealed class HolderB : Tracked { public Cell<B> C; public int Id; }

static class P
{
    static int Locals(int i)
    {
        var ca = new Cell<A>();
        ca.Set(new A { Id = i });
        var cb = new Cell<B>();
        cb.Set(new B { Tag = "b" + i });
        return ca.V.Id + cb.V.Tag.Length + ca.Sets + cb.Sets;
    }

    static int Heaps(int i)
    {
        var ha = new HolderA { Id = i };
        ha.C.Set(new A { Id = i + 1, Owner = ha });
        var hb = new HolderB { Id = i + 2 };
        hb.C.Set(new B { Tag = "t", Owner = hb });
        return ha.C.V.Owner.Id + hb.C.V.Owner.Id + ha.C.Sets;
    }

    static void Main()
    {
        int total = 0;
        for (int i = 0; i < 6; i++) total += Locals(i) + Heaps(i);
        Console.WriteLine(total);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("live: " + Tracked.Live);
    }
}
