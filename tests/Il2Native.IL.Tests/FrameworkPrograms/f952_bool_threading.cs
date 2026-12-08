// Jump threading of a materialized condition (Ir/BoolThreading.cs): `bool ok = A(x) && B(x); if (ok)` makes ok a phi of
// B's value and 0, then branches on it; the edge whose input is the constant 0 goes straight to the else side.
// IL2NATIVE_BOOL_THREADING_BREAK=1 (the rule broken: the edge goes the way the branch does not) sends the calls where A
// is false to the then side: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)] static bool A(int x) => x > 2;
    [MethodImpl(MethodImplOptions.NoInlining)] static bool B(int x) => x % 2 == 0;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Both(int x)
    {
        bool ok = A(x) && B(x);
        if (ok) return "both";
        return "not";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Either(int x)
    {
        bool any = A(x) || B(x);
        if (!any) return "neither";
        return "some";
    }

    static void Main(string[] args)
    {
        for (int i = 0; i < 6; i++) Console.WriteLine(i + " " + Both(i + args.Length) + " " + Either(i + args.Length));
    }
}
