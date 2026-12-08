// Slot promotion (Ir/SlotPromotion.cs, run by Phases.PlanMethod after inlining): a local whose address is taken only for a
// load or a store of its own type right there (an inlined `ref` helper, Int32.Equals through ldarga in generic code) is
// read and written as a plain variable and leaves the frame. The results below are what the stores through the addresses
// made. IL2NATIVE_SLOT_PROMOTION_BREAK=1 (the rule broken: a store through the address is dropped) leaves each variable
// with its old value: the counts and sums come out wrong, and the comparisons see the starting values.
using System;
using System.Collections.Generic;

static class P
{
    static void Inc(ref int v) => v++;
    static void Add(ref long v, long d) => v += d;
    static void Scale(ref double v, double f) => v *= f;
    static void Half(ref float v) => v /= 2;
    static void Swap(ref int a, ref int b) { int t = a; a = b; b = t; }

    static long Ints(int n)
    {
        long s = 0;
        int i = 0;
        for (int k = 0; k < n; k++) { Inc(ref i); s += i; }
        return s;
    }

    static long Longs(int n)
    {
        long acc = 1;
        for (int i = 0; i < n; i++) Add(ref acc, i * 3L);
        return acc;
    }

    static double Doubles(int n)
    {
        double d = 1.5;
        for (int i = 0; i < n; i++) Scale(ref d, 1.25);
        return d;
    }

    static float Floats(int n)
    {
        float f = 1024;
        for (int i = 0; i < n; i++) Half(ref f);
        return f;
    }

    static int Swaps(int n)
    {
        int a = 1, b = 2, s = 0;
        for (int i = 0; i < n; i++) { Swap(ref a, ref b); s = s * 3 + a; }
        return s;
    }

    static bool Same<T>(T x, T y) where T : IEquatable<T> => x.Equals(y);

    static int Count<T>(List<T> l, T v) where T : IEquatable<T>
    {
        int c = 0;
        foreach (var x in l) if (Same(x, v)) c++;
        return c;
    }

    static void Main()
    {
        Console.WriteLine(Ints(100));
        Console.WriteLine(Longs(50));
        Console.WriteLine(Doubles(10).ToString("R"));
        Console.WriteLine(Floats(7).ToString("R"));
        Console.WriteLine(Swaps(9));
        var l = new List<int> { 1, 2, 3, 2, 2, 5 };
        Console.WriteLine(Count(l, 2) + " " + Count(new List<long> { 4, 4, 1 }, 4L) + " " + Count(new List<double> { 0.5, 1.5 }, 1.5));
    }
}
