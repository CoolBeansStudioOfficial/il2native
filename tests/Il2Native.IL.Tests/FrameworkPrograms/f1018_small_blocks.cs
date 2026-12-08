// A copy of a known size up to 64 bytes becomes word loads and stores, all loads first (IL/Opt/SmallBlocks.cs). Here
// 12- and 20-byte structs copied between array elements, through refs and out of a field.
// IL2NATIVE_NO_SMALL_BLOCKS=1: the same output.
// IL2NATIVE_SMALL_BLOCKS_BREAK=1 (a copy whose size is not a multiple of 8 loses its last 4 bytes) prints stale fields.
using System;
using System.Runtime.CompilerServices;

struct Three { public int A, B, C; }
struct Five { public int A, B, C, D, E; }

static class Program
{
    static Five s_five;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Copy(ref Three dst, ref Three src) => dst = src;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Five Read() => s_five;

    static void Main()
    {
        var t = new Three[4];
        for (int i = 0; i < t.Length; i++) t[i] = new Three { A = i + 1, B = 10 * (i + 1), C = 100 * (i + 1) };
        Copy(ref t[0], ref t[3]);
        t[1] = t[2];
        foreach (var x in t) Console.WriteLine(x.A + " " + x.B + " " + x.C);
        s_five = new Five { A = 1, B = 2, C = 3, D = 4, E = 5 };
        var f = Read();
        Console.WriteLine(f.A + f.B + f.C + " " + f.D + " " + f.E);
        var g = new Five[2];
        g[1] = f;
        g[0] = g[1];
        Console.WriteLine(g[0].E + " " + g[1].E);
    }
}
