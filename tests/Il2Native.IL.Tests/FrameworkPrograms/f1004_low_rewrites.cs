// The middle end's rewrites of whole functions and branches (IL/Opt): a conditional step `if (c) x += k` made without a branch
// (IfConvert: x + c * k), functions whose bodies are the same code merged into one (Forwards.MergeIdenticalBodies: two bodies
// that differ only in a constant are not the same), and a function that only passes its own arguments on, in order, made a
// forwarder of its callee (Forwards.ForwardPureForwarders: one that passes them in another order is not).
// IL2NATIVE_MERGE_BREAK=1 (a body's constants left out of its key) merges Seven, Nine and Eleven.
using System;
using System.Runtime.CompilerServices;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int CountOver(int[] xs, int limit)
    {
        int n = 0;
        foreach (var x in xs) if (x > limit) n += 3;
        return n;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long SumEven(int[] xs)
    {
        long s = 0;
        for (int i = 0; i < xs.Length; i++) if ((xs[i] & 1) == 0) s += 5;
        return s;
    }

    [MethodImpl(MethodImplOptions.NoInlining)] static int Seven(int x) => x * 7 + 1;
    [MethodImpl(MethodImplOptions.NoInlining)] static int Nine(int x) => x * 9 + 1;
    [MethodImpl(MethodImplOptions.NoInlining)] static int Eleven(int x) => x * 11 + 1;

    // (a loop: too large to be inlined, so the callers' calls stay calls)
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Sub(int a, int b)
    {
        int r = 0;
        for (int i = 0; i < a; i++) r += 10 + (i & b);
        return r - b * 100;
    }
    [MethodImpl(MethodImplOptions.NoInlining)] static int Flip(int a, int b) => Sub(b, a);
    [MethodImpl(MethodImplOptions.NoInlining)] static int Same(int a, int b) => Sub(a, b);

    static int Main(string[] args)
    {
        // (values the compiler cannot know: the calls below are made, not folded)
        int two = args.Length + 2, three = args.Length + 3, four = args.Length + 4;
        var xs = new[] { 1, 8, 3, 12, 5, 20, 7, 4 };
        Console.WriteLine($"if-convert {CountOver(xs, 4)} {CountOver(xs, 100)} {SumEven(xs)}");
        Console.WriteLine($"merge {Seven(two)} {Nine(two)} {Eleven(two)}");
        Console.WriteLine($"forward {Flip(three, four)} {Same(three, four)}");
        return 0;
    }
}
