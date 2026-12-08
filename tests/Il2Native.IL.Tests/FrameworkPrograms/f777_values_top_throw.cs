// Values (design-lead-6 DECISION 00:03, test 777): a condition that is Top only behind a callee that never returns (it
// always throws). The engine never gets a value for Never's return, so the branch on it goes no way (ImportFacts.NoWay, a
// trap the throw keeps from being reached); the monotonicity check stays clean, and the output is .NET's.
using System;

static class Program
{
    static int s_n;
    static int Never() { s_n++; throw new InvalidOperationException("never returns " + s_n); }

    static void Main()
    {
        try
        {
            int v = Never();
            if (v > 0) Console.WriteLine("positive");
            else Console.WriteLine("not positive");
        }
        catch (InvalidOperationException e) { Console.WriteLine("caught: " + e.Message); }
        Console.WriteLine("done");
    }
}
