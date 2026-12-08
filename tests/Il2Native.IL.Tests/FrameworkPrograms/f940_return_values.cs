// Program facts (Reach): a method's value is its returns' values met; a method that returns 1 on one path and 2 on
// another has no constant value, and its callers' branches on it stay.
// IL2NATIVE_RETURN_VALUES_BREAK=1 (the rule broken: the first return's value is the method's) folds the callers'
// branches to the first return's constant: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Mode(int n)
    {
        if (n > 2) return 1;
        return 2;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string? Name(int n)
    {
        if (n == 0) return null;
        return "named";
    }

    static void Main(string[] args)
    {
        for (int i = 0; i < 5; i++)
            Console.WriteLine(i + " " + (Mode(i + args.Length) == 1 ? "high" : "low") + " " + (Name(i + args.Length) == null ? "none" : "some"));
    }
}
