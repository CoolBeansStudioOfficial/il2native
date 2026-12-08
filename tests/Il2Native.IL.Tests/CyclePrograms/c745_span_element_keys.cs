// live: 1
// Span element addresses are placed (Memory/TypeRoots.cs, rule 1): a params span of references made in one method and read in
// another, an [InlineArray] local of references written through its indexer, copied by value and read from the copy, a span
// over an array of a class hierarchy, and a span over two fields of a struct (MemoryMarshal.CreateReadOnlySpan over the first,
// read at the second). Each case has its own owner and element types, and the only other value that reaches its slots is a
// string, so the element read alone closes the case's cycle (the owner's object slot pointing at the element): if the element's
// set missed the element's type, that store would be a plain counted reference and the cycle would never be freed. Every cycle
// is let go; the long-lived log alone is left. With IL2NATIVE_NO_ROOT_SPANS=1 the same output (those reads are unknown, and the
// stores links).
// IL2NATIVE_ROOT_SPANS_BREAK=1 (an element move names only the block it started at) misses the second field's cycle.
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

abstract class Shape1 : Tracked { public object Owner; public abstract int Size { get; } }
class Square1 : Shape1 { public override int Size => 4; }
class Circle1 : Shape1 { public override int Size => 1; }
class Owner1 : Tracked { public object Any = "none"; public int Total; }

abstract class Shape2 : Tracked { public object Owner; public abstract int Size { get; } }
class Square2 : Shape2 { public override int Size => 4; }
class Circle2 : Shape2 { public override int Size => 1; }
class Owner2 : Tracked { public object Any = "none"; public int Total; }

abstract class Shape3 : Tracked { public object Owner; public abstract int Size { get; } }
class Square3 : Shape3 { public override int Size => 4; }
class Circle3 : Shape3 { public override int Size => 1; }
class Owner3 : Tracked { public object Any = "none"; public int Total; }

class Elem4 : Tracked { public object Owner; public int Size = 3; }
class Owner4 : Tracked { public object Any = "none"; public int Total; }

[InlineArray(3)]
struct Three2 { Shape2 _e0; }

struct Pair4 { public object A; public object B; }

static class P
{
    static readonly Log s_log = new Log();

    // (read in another method than the one that made the buffer)
    static void Close(Owner1 o, params ReadOnlySpan<Shape1> shapes)
    {
        foreach (var s in shapes) { s.Owner = o; o.Total += s.Size; }
        o.Any = shapes[shapes.Length - 1];
    }

    static void ParamsSpan(int i)
    {
        var o = new Owner1();
        Close(o, new Square1(), new Circle1(), i % 2 == 0 ? new Square1() : new Circle1());
        s_log.Sum += o.Total;
    }

    static Three2 Fill()
    {
        var buf = new Three2();
        buf[0] = new Circle2(); buf[1] = new Square2(); buf[2] = new Circle2();
        return buf;
    }

    static void InlineCopy(int i)
    {
        var o = new Owner2();
        Three2 copy = Fill();            // (a copy by value of the callee's local buffer)
        Three2 again = copy;
        for (int k = 0; k < 3; k++) { again[k].Owner = o; o.Total += again[k].Size; }
        o.Any = again[i % 3];
        s_log.Sum += o.Total;
    }

    static void ArraySpan(int i)
    {
        var o = new Owner3();
        Shape3[] arr = { new Square3(), new Circle3(), new Square3() };
        Span<Shape3> s = arr.AsSpan(i % 2);
        foreach (var x in s) { x.Owner = o; o.Total += x.Size; }
        o.Any = s[0];
        s_log.Sum += o.Total;
    }

    static void FieldSpan(int i)
    {
        var o = new Owner4();
        var pair = new Pair4 { A = "text " + i, B = new Elem4() };
        ReadOnlySpan<object> both = MemoryMarshal.CreateReadOnlySpan(ref pair.A, 2);
        o.Any = both[1];                // (B, through a span made over A, which holds only strings)
        ((Elem4)both[1]).Owner = o;
        o.Total += ((string)both[0]).Length + ((Elem4)both[1]).Size;
        s_log.Sum += o.Total;
    }

    static void Main()
    {
        for (int i = 0; i < 20; i++) { ParamsSpan(i); InlineCopy(i); ArraySpan(i); FieldSpan(i); }
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(s_log.Sum);
    }
}
