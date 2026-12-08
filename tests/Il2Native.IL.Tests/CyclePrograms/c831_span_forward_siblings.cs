// live: 1
// Forward moves over a struct's object fields reach the fields after the start (Memory/TypeRoots.cs, the span rule): a span
// made over the middle one of three (MemoryMarshal.CreateSpan(ref t.B, 2)) written at index 1, and Unsafe.Add(ref t.A, 2) with
// a constant offset, each write the last field C, which is then read by name (the struct is held in a class's field, so that its fields are read through their own keys). The struct is laid out in declaration order (as
// CoreLib's TwoObjects is), so .NET writes C too. The element written closes a cycle to its owner through that read of C: if
// C's set missed the element's type, the owner's store would be a plain counted reference and the cycle would never be freed.
// The first field holds only strings throughout. Every cycle is let go; the long-lived log alone is left.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Log : Tracked { public int Sum; }
class Elem1 : Tracked { public object Owner; public int Size = 3; }
class Owner1 : Tracked { public object Any = "none"; public int Total; }
class Elem2 : Tracked { public object Owner; public int Size = 5; }
class Owner2 : Tracked { public object Any = "none"; public int Total; }

struct Three1 { public object A; public object B; public object C; }
struct Three2 { public object A; public object B; public object C; }
sealed class Box1 : Tracked { public Three1 S; }
sealed class Box2 : Tracked { public Three2 S; }

static class P
{
    static readonly Log s_log = new Log();

    static void SpanFromMiddle(int i)
    {
        var o = new Owner1();
        var box = new Box1 { S = new Three1 { A = "first " + i, B = "middle", C = "last" } };
        Span<object> s = MemoryMarshal.CreateSpan(ref box.S.B, 2);
        s[1] = new Elem1 { Size = i % 3 };
        o.Any = box.S.C;                // (C, written through a span made over B)
        ((Elem1)o.Any).Owner = o;
        o.Total += ((string)box.S.A).Length + ((string)box.S.B).Length + ((Elem1)o.Any).Size;
        s_log.Sum += o.Total;
    }

    static void ConstantAdd(int i)
    {
        var o = new Owner2();
        var box = new Box2 { S = new Three2 { A = "first", B = "middle " + i, C = "last" } };
        Unsafe.Add(ref box.S.A, 2) = new Elem2 { Size = i % 5 };
        o.Any = box.S.C;                // (C, written at A + 2)
        ((Elem2)o.Any).Owner = o;
        o.Total += ((string)box.S.A).Length + ((string)box.S.B).Length + ((Elem2)o.Any).Size;
        s_log.Sum += o.Total;
    }

    static void Main()
    {
        for (int i = 0; i < 20; i++) { SpanFromMiddle(i); ConstantAdd(i); }
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(s_log.Sum);
    }
}
