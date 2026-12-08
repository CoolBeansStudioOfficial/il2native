// Constant propagation (Reach/Sccp.cs): a variable that lives across a protected region is loaded with every store's
// value met (an exception may leave the region between any two instructions, so any store may be the one a load sees).
// IL2NATIVE_VAR_VALUES_BREAK=1 (the rule broken: a load sees only the first store) folds the loads after the region to
// the value stored before it: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Maybe(int n) { if (n > 0) throw new InvalidOperationException("n"); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Stage(int n)
    {
        int x = 1;
        try { x = 2; Maybe(n); x = 3; }
        catch (InvalidOperationException) { x += 10; }
        // (a branch on x: the value only reaches the code through a decided branch)
        return x == 1 ? 100 : x == 3 ? 300 : x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Label(int n)
    {
        string s = "start";
        try { Maybe(n); s = "done"; }
        finally { if (n > 5) s = "late"; }
        return s == "start" ? "unchanged" : s;
    }

    static void Main(string[] args)
    {
        Console.WriteLine("stage " + Stage(args.Length) + " " + Stage(1 + args.Length));
        Console.WriteLine("label " + Label(args.Length));
        try { Console.WriteLine(Label(9 + args.Length)); } catch (InvalidOperationException) { Console.WriteLine("label threw"); }
    }
}
