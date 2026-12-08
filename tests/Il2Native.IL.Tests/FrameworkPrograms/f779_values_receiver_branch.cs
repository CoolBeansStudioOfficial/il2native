// Values (docs/design/SHIFT-6.md 2.7, test 779): the value behind a primitive's receiver, in a block that runs only once a
// condition is known. G8's true comes back through nine calls, each with an effect, so in the engine the branch is Top at
// first and its block runs neither way (ImportFacts.NoWay). The calls in it record no receiver until it runs. Unknown
// would then be a contribution that rises (Bottom, then 7) when the block starts to run, so a call with no receiver
// recorded contributes nothing, and only a call the final body makes in code that runs gets Bottom
// (design-lead-6, shift-6 025437). The twin, H8, is false, so its block never runs.
// Then Sccp.Bin's folds (E2): an absorbing operand decides the result whatever the other one is (Never() & dead is 0, as
// Roslyn compiles a compile-time switch's &&; AllOnes() | x is -1; Zero() * x is 0), and an and of a range [5, 1000] with a
// mask above it (0x40000000) is 0 (design-lead-6 shift-6 023812). Each error path behind them (Fail1..Fail4) is never
// reached; each twin (Fail5..Fail8: an operand that is not absorbing, a mask inside the range) keeps it, and 8's runs. The
// output is .NET's.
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

    static bool Never() { s_calls++; return false; }
    static bool Sometimes(string[] args) { s_calls++; return args.Length > 3; }
    static int AllOnes() { s_calls++; return -1; }
    static int Zero() { s_calls++; return 0; }
    static int Two() { s_calls++; return 2; }
    static void Fail(int which) => Console.WriteLine("fail " + which);

    static void Masked(int x)
    {
        if ((x & 0x40000000) != 0) Fail(4);
        if ((x & 0x100) != 0) Fail(8);
    }

    static void Main(string[] args)
    {
        bool dead = args.Length > 5;
        if (Never() & dead) Fail(1);
        if (Sometimes(args) & dead) Fail(5);
        if ((AllOnes() | args.Length) != -1) Fail(2);
        if ((Two() | args.Length) != 2) Fail(6);
        if (Zero() * args.Length != 0) Fail(3);
        if (Two() * args.Length != 0) Fail(7);
        Masked(5);
        Masked(1000);
        long seven = 7;
        if (G8()) Console.WriteLine("G " + seven.ToString() + " " + seven.CompareTo(args.Length) + " " + ((ulong)seven).GetHashCode());
        short four = 4;
        if (H8()) Console.WriteLine("H " + four.ToString() + " " + four.CompareTo((short)args.Length));
        Console.WriteLine("calls " + s_calls);
    }
}
