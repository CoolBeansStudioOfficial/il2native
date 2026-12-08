// live: 1
// A move back from a field reaches the fields before it (Memory/TypeRoots.cs, the span rule: Unsafe.Subtract is never a forward
// move, so every object field of the struct stays in the block): Unsafe.Subtract(ref t.C, 2) writes the first field A, which is
// then read by name. The struct is laid out in declaration order (as CoreLib's TwoObjects is), so .NET writes A too. The element
// written closes a cycle to its owner through that read of A: if A's set missed the element's type (a forward-only rule would
// leave it out), the owner's store would be a plain counted reference and the cycle would never be freed. Every cycle is let go;
// the long-lived log alone is left.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Log : Tracked { public int Sum; }
class Elem : Tracked { public object Owner; public int Size = 3; }
class Owner : Tracked { public object Any = "none"; public int Total; }

struct Three { public object A; public object B; public object C; }

static class P
{
    static readonly Log s_log = new Log();

    static void Back(int i)
    {
        var o = new Owner();
        var t = new Three { A = "first", B = "middle", C = "last " + i };
        Unsafe.Subtract(ref t.C, 2) = new Elem { Size = i % 7 };
        o.Any = t.A;                    // (A, written at C - 2)
        ((Elem)t.A).Owner = o;
        o.Total += ((string)t.B).Length + ((string)t.C).Length + ((Elem)o.Any).Size;
        s_log.Sum += o.Total;
    }

    static void Main()
    {
        for (int i = 0; i < 20; i++) Back(i);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(s_log.Sum);
    }
}
