// Integer ranges in the constant propagation (Reach/Sccp.cs, off by default, IL2NATIVE_RANGES=1 to turn on): a method's argument met
// over its direct calls is a range, comparisons decided for all of it fold, and nothing else may: values at the range's
// ends, sums that would wrap, unsigned comparisons of negative values, a loop counter (widened to unknown), conversions.
using System;
using System.Runtime.CompilerServices;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Code(int page)
    {
        if (page < 0) return "negative " + page;
        if (page > 70000) return "large " + page;
        if (page == 65001) return "utf8";
        return "page " + page;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Edge(int x)
    {
        int y = x + 2147483000;            // wraps for x above 647
        string s = y < 0 ? "wrapped" : "fits";
        if ((uint)x < 10u) s += " small-unsigned";
        if ((long)x * 3 > 1000) s += " big";
        short h = (short)x;
        return s + " " + h;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Count(int n)
    {
        int i = 0, sum = 0;
        while (i < n) { sum += i; i++; }
        return i > 5 ? sum : -sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Masked(int v)
    {
        int m = v & 7;
        return m > 7 ? "impossible" : m < 0 ? "never" : "mask " + m;
    }

    static void Main()
    {
        Console.WriteLine(Code(0) + ", " + Code(1200) + ", " + Code(65001) + ", " + Code(70000));
        Console.WriteLine(Edge(0) + " | " + Edge(647) + " | " + Edge(648) + " | " + Edge(40000) + " | " + Edge(-5));
        Console.WriteLine(Count(3) + " " + Count(10) + " " + Count(0));
        Console.WriteLine(Masked(-1) + " " + Masked(13) + " " + Masked(int.MaxValue));
    }
}
