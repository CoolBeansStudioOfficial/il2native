// A struct local whose address goes only into loads, stores and copies of known size gets a variable per field and
// leaves the frame (IL/Opt/FrameSlots.cs); one whose address goes into a call that is not inlined stays in memory.
// Here a struct filled by a big method through `ref` and one through `out`, next to locals kept in variables.
// IL2NATIVE_NO_FRAME_SLOTS=1: the same output.
// IL2NATIVE_FRAME_SLOTS_BREAK=1 (an address passed to a call does not keep its slot in memory) prints what the callee
// never wrote.
using System;
using System.Runtime.CompilerServices;

struct Pair { public int X, Y; }
struct Box { public long L; public int I; public double D; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Fill(ref Pair p, int seed)
    {
        for (int i = 0; i < seed; i++) { p.X += i; p.Y += i * i; }
        if (p.X > 1000) throw new InvalidOperationException("too big " + p.X);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Make(out Box b, int n)
    {
        b = default;
        for (int i = 0; i < n; i++) { b.L += 1L << i; b.I ^= i * 7; b.D += 0.5 * i; }
        if (b.I == 12345) Console.WriteLine("odd");
    }

    static void Main()
    {
        var p = new Pair { X = 1, Y = 2 };
        var q = new Pair { X = 3, Y = 4 };
        Fill(ref p, 6);
        var r = q;
        r.X += p.X;
        Console.WriteLine(p.X + " " + p.Y + " " + r.X + " " + r.Y);
        Make(out Box b, 10);
        var c = b;
        Console.WriteLine(c.L + " " + c.I + " " + c.D);
    }
}
