// Values (docs/design/SHIFT-6.md 2.7, test 779): the value behind a primitive's receiver, in a block that runs only once a
// condition is known. G8's true comes back through nine calls, each with an effect, so in the engine the branch is Top at
// first and its block runs neither way (ImportFacts.NoWay). The calls in it record no receiver until it runs. Unknown
// would then be a contribution that rises (Bottom, then 7) when the block starts to run, so a call with no receiver
// recorded contributes nothing, and only a call the final body makes in code that runs gets Bottom
// (design-lead-6, shift-6 025437). The twin, H8, is false, so its block never runs. The output is .NET's.
using System;

static class Program
{
    static int s_calls;

    static bool G0() { s_calls++; return true; }
    static bool G1() { s_calls++; return G0(); }
    static bool G2() { s_calls++; return G1(); }
    static bool G3() { s_calls++; return G2(); }
    static bool G4() { s_calls++; return G3(); }
    static bool G5() { s_calls++; return G4(); }
    static bool G6() { s_calls++; return G5(); }
    static bool G7() { s_calls++; return G6(); }
    static bool G8() { s_calls++; return G7(); }

    static bool H0() { s_calls++; return false; }
    static bool H1() { s_calls++; return H0(); }
    static bool H2() { s_calls++; return H1(); }
    static bool H3() { s_calls++; return H2(); }
    static bool H4() { s_calls++; return H3(); }
    static bool H5() { s_calls++; return H4(); }
    static bool H6() { s_calls++; return H5(); }
    static bool H7() { s_calls++; return H6(); }
    static bool H8() { s_calls++; return H7(); }

    static void Main(string[] args)
    {
        long seven = 7;
        if (G8()) Console.WriteLine("G " + seven.ToString() + " " + seven.CompareTo(args.Length) + " " + ((ulong)seven).GetHashCode());
        short four = 4;
        if (H8()) Console.WriteLine("H " + four.ToString() + " " + four.CompareTo((short)args.Length));
        Console.WriteLine("calls " + s_calls);
    }
}
