// Three of the WASM back end's rules: a two-way branch can go straight to a loop's or a merge's label, its false
// edge on the negated condition (Wasm/LowStructure.cs, DirectLabel); a variable-size copy of 8 to 16 bytes reads both
// its words before it writes either, so a copy over its own source is right (Wasm/SmallBlocks.cs); a branch on
// `x != 0` branches on x, but on `x != k` for another k it keeps the compare (Wasm/Peephole.cs FinalTidy). Here loops,
// `??`, an overlapping Array.Copy of 12 bytes, and branches on `x != 3`.
// IL2NATIVE_NO_DIRECT_BRANCHES=1, IL2NATIVE_NO_SMALL_COPIES=1, IL2NATIVE_NO_FINAL_TIDY=1: the same output.
// IL2NATIVE_DIRECT_BRANCHES_BREAK=1 (the false edge taken on the condition itself) takes the wrong edges.
// IL2NATIVE_SMALL_COPIES_BREAK=1 (the first word written before the last is read) copies the wrong elements.
// IL2NATIVE_FINAL_TIDY_BREAK=1 (`x != 3` taken as x) takes the wrong arms.
using System;
using System.Runtime.CompilerServices;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Fib(int n)
    {
        long a = 0, b = 1;
        int i = 0;
        do { long t = a + b; a = b; b = t; i++; } while (i < n);
        return a;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Either(string a, string b) => (a ?? b) + "!";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Shift(int count)
    {
        var a = new int[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        Array.Copy(a, 0, a, 1, count);
        return string.Join(",", a);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Count(int[] xs)
    {
        int c = 0;
        foreach (var x in xs) if (x != 3) c += x;
        return c;
    }

    static int Main(string[] args)
    {
        int k = args.Length;
        for (int n = 1; n < 12; n += 3) Console.WriteLine("fib " + n + " = " + Fib(n + k));
        Console.WriteLine(Either(k > 5 ? null : "left", "right") + Either(k < 5 ? null : "left", "right"));
        Console.WriteLine(Shift(3 + k));
        Console.WriteLine(Shift(2 + k));
        Console.WriteLine(Count(new[] { 1, 3, 0, 3, 5, 7 + k }));
        return 0;
    }
}
