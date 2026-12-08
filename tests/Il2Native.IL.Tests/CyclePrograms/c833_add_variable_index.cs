// live: 1
// A move by an offset the compiler cannot see keeps every object field of the struct (held in a class's field, so that its
// fields are read through their own keys) in the block (Memory/TypeRoots.cs, the span
// rule: Unsafe.Add from the middle field B with a run-time offset of -1, 0 or 1 is not a forward move), so the element lands in
// A, B or C by the round's number, and each field's read by name must see it. The struct is laid out in declaration order (as
// CoreLib's TwoObjects is), so .NET writes the same field. The element written closes a cycle to its owner through the read of
// the field it landed in: if that field's set missed the element's type, the owner's store would be a plain counted reference
// and the cycle would never be freed. Every cycle is let go; the long-lived log alone is left.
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
class OwnerA : Tracked { public object Any = "none"; }
class OwnerB : Tracked { public object Any = "none"; }
class OwnerC : Tracked { public object Any = "none"; }

struct Three { public object A; public object B; public object C; }
sealed class Box : Tracked { public Three S; }

static class P
{
    static readonly Log s_log = new Log();

    static void Anywhere(int i)
    {
        var box = new Box { S = new Three { A = "first", B = "middle", C = "last" } };
        int k = i % 3 - 1;
        Unsafe.Add(ref box.S.B, k) = new Elem { Size = i % 4 };
        // (the field it landed in, read by name into an owner of its own type, so that each owner's slot holds that field's read
        // alone)
        Elem e;
        if (k < 0) { var o = new OwnerA(); o.Any = box.S.A; e = (Elem)o.Any; e.Owner = o; }
        else if (k == 0) { var o = new OwnerB(); o.Any = box.S.B; e = (Elem)o.Any; e.Owner = o; }
        else { var o = new OwnerC(); o.Any = box.S.C; e = (Elem)o.Any; e.Owner = o; }
        s_log.Sum += k + 1 + e.Size;
    }

    static void Main()
    {
        for (int i = 0; i < 21; i++) Anywhere(i);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(s_log.Sum);
    }
}
