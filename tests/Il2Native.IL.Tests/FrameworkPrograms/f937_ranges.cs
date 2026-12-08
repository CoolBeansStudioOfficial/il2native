// Constant propagation (Reach/Sccp.cs): integer ranges. A sum's range is the sum of the ends; a difference's runs from
// the first lower end less the second upper end to the first upper end less the second lower end. A comparison that
// holds for every pair of values in the ranges, or for none, folds.
// IL2NATIVE_RANGES_BREAK=1 (the rule broken: a difference's upper end is the upper ends' difference) narrows r - s too
// far, so a comparison folds that the run can take either way: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

static class P
{
    static readonly int[] s_bits = [0, 1, 1, 0];

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Diff(int a, int b)
    {
        int r = a != 0 ? 3 : 1;
        int s = b != 0 ? 2 : 0;
        int d = r - s;
        // (d is -1 .. 3: d > 2 is decided only by the run; d < 5 always holds)
        return (d > 2 ? "big" : "small") + (d < 5 ? "" : "!") + d;
    }

    static void Main(string[] args)
    {
        Console.WriteLine("diff " + Diff(s_bits[1] + args.Length, s_bits[0] + args.Length) + " " + Diff(s_bits[0] + args.Length, s_bits[2] + args.Length));
    }
}
