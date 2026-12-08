// Calls evaluated at compile time (Reach/PureCalls.cs): a static call with constant arguments is replaced by its value
// only when the callee, under those constants, provably does nothing observable: every call it makes must itself be
// such a call. A callee that writes to the console is not pure, whatever it returns.
// IL2NATIVE_PURE_CALLS_BREAK=1 (the rule broken: any call in the callee is allowed) evaluates Logged(3) away with its
// writes: the module no longer runs as .NET does.
using System;

static class P
{
    static int Logged(int k)
    {
        Console.WriteLine("logged " + k);
        return k * 2;
    }

    static int Pure(int k) => k < 0 ? -k : k + 1;

    static void Main(string[] args)
    {
        Console.WriteLine("value " + Logged(3));
        Console.WriteLine("pure " + Pure(4) + " " + Pure(-2));
    }
}
