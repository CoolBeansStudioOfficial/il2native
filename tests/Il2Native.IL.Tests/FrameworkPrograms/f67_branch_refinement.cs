// Branch refinement and variable values in the constant propagation (Reach/Sccp.cs: on with IL2NATIVE_RANGES=1,
// off by default), and the arguments and value of a P/Invoke the runtime serves (ProgramFacts.Native,
// IL2NATIVE_NATIVE_FACTS=1 to turn on): a value is narrowed only on the edges its comparison decides, a variable written in a try
// is every value it may hold (the zero it starts with included), and an exception between two stores leaves the first.
using System;
using System.Runtime.CompilerServices;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Clamp(int n)
    {
        if (n <= 0) return 0;
        if (n > 100) return 100;
        return n;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Use(int v) => v < 0 ? "negative" : v > 100 ? "large" : v == 0 ? "zero" : "in range " + v;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Unsigned(int i, int len)
    {
        if ((uint)i < (uint)len) return i;
        return -1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int InTry(int k)
    {
        int r = 0;
        try
        {
            r = 5;
            if (k == 3) throw new InvalidOperationException("three");
            r = k * 2;
        }
        catch (InvalidOperationException) { }
        finally { r += 1; }
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Neg(int x)
    {
        if (x > -10) return "above -10: " + x;
        if (x == int.MinValue) return "min";
        return "below: " + x;
    }

    static void Main()
    {
        Console.WriteLine(Use(Clamp(-5)) + ", " + Use(Clamp(0)) + ", " + Use(Clamp(7)) + ", " + Use(Clamp(1000)));
        Console.WriteLine(Unsigned(3, 10) + " " + Unsigned(-1, 10) + " " + Unsigned(10, 10) + " " + Unsigned(0, 0));
        Console.WriteLine(InTry(1) + " " + InTry(3) + " " + InTry(-4));
        Console.WriteLine(Neg(0) + " | " + Neg(-10) + " | " + Neg(int.MinValue) + " | " + Neg(-50));
        Console.Out.Write(new string('w', 3000));
        Console.Out.WriteLine();
        Console.WriteLine("after a long write");
    }
}
