// An allocation of a small class reuses the block of its size freed last (Lower/AllocClasses.cs, the size's class function):
// the block is cleared first, so every field of the new object starts at its default, whatever the freed object held.
// Objects of three sizes are made, filled, let go and made again, each read back before anything is written to it.
// IL2NATIVE_NO_ALLOC_CLASSES=1: Rt.AllocObject's call, the same output.
// IL2NATIVE_ALLOC_CLASSES_BREAK=1 (the freed block handed out without being cleared) shows the old values.
using System;
using System.Runtime.CompilerServices;

sealed class Small { public int A; public int B; }
sealed class Mid { public long X; public long Y; public string? S; public double D; }
sealed class Big { public long P0, P1, P2, P3, P4, P5, P6, P7; public object? O; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static long Fill(Small s) { s.A = 11; s.B = 12; return s.A + s.B; }
    [MethodImpl(MethodImplOptions.NoInlining)] static long Fill(Mid m) { m.X = 21; m.Y = 22; m.S = "mid"; m.D = 2.5; return m.X + m.Y; }
    [MethodImpl(MethodImplOptions.NoInlining)] static long Fill(Big b) { b.P0 = b.P3 = b.P7 = 31; b.O = new int[1]; return b.P0 + b.P7; }

    // (read through an opaque call: a field of a new object read where it was made is known to be its default)
    [MethodImpl(MethodImplOptions.NoInlining)] static T Pass<T>(T x) => x;

    static int Main()
    {
        for (int round = 0; round < 3; round++)
        {
            long f = Fill(new Small()) + Fill(new Mid()) + Fill(new Big());
            var s = Pass(new Small());
            var m = Pass(new Mid());
            var b = Pass(new Big());
            Console.WriteLine($"{round} {f}: {s.A} {s.B} | {m.X} {m.Y} {m.S == null} {m.D} | {b.P0} {b.P3} {b.P7} {b.O == null}");
        }
        return 0;
    }
}
