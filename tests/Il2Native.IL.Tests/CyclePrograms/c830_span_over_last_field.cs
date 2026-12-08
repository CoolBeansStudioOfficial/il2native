// live: 1
// A span made over the last of a class's two object fields (MemoryMarshal.CreateSpan(ref h.G, 1)) writes G alone: the span
// rule of Memory/TypeRoots.cs moves forward from G (a span's index is never below its start), and no field of the class's
// layout comes after G of the same type, so F keeps only what is stored in it (SolverChecks' typesets_escape case, as a
// program). The element written through the span closes a cycle back to its holder, read through G: if G's set missed the
// element's type, that store would be a plain counted reference and the cycle would never be freed. Every cycle is let go;
// the long-lived log alone is left.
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
sealed class Holder : Tracked { public object F; public object G; }
sealed class Marker : Tracked { public object Owner; public int Size = 3; public override string ToString() => "m"; }
sealed class Other : Tracked { public override string ToString() => "o"; }

static class P
{
    static readonly Log s_log = new Log();

    [MethodImpl(MethodImplOptions.NoInlining)] static object ReadF(Holder h) => h.F;
    [MethodImpl(MethodImplOptions.NoInlining)] static object ReadG(Holder h) => h.G;

    static string Round(int i)
    {
        var h = new Holder { F = new Other(), G = new Other() };
        Span<object> s = MemoryMarshal.CreateSpan(ref h.G, 1);
        s[0] = new Marker { Size = i % 4 };
        ((Marker)ReadG(h)).Owner = h;   // (the cycle h.G -> marker -> h, closed through G's read)
        s_log.Sum += ((Marker)ReadG(h)).Size;
        return ReadF(h) + "" + ReadG(h);
    }

    static void Main()
    {
        string last = "";
        for (int i = 0; i < 20; i++) last = Round(i);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(last);
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(s_log.Sum);
    }
}
