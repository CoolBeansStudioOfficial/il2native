// If-conversion (Ir/IfConversion.cs): a branch around a few pure numeric operations whose results meet in a phi becomes
// the operations done always and a select. Only operations that cannot trap move: a division by a value the branch
// guards stays behind its branch.
// IL2NATIVE_IF_CONVERSION_BREAK=1 (the rule broken: a division moves too) divides by zero where the guard said not to:
// the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Ratio(int x, int d)
    {
        int q = -1;
        if (d != 0) q = x / d;
        return q;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Count(int len, int sum)
    {
        if (len == 3) sum++;
        return sum;
    }

    static void Main(string[] args)
    {
        Console.WriteLine("ratio " + Ratio(10, 2 + args.Length) + " " + Ratio(10, args.Length) + " " + Ratio(-9, 3));
        Console.WriteLine("count " + Count(3, 4 + args.Length) + " " + Count(2, 4));
    }
}
