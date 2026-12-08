// Program facts (Reach): an argument that is the same constant at every call the propagation saw is that constant in the
// method's body, but only for a method reached by no other way: one whose address is taken (a delegate, ldftn) may be
// called with anything, so its arguments are not known.
// IL2NATIVE_CONSTANT_ARGS_BREAK=1 (the rule broken: a taken address does not count) folds Pick's argument to the direct
// calls' constant, so the delegate's calls take the same branch: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Pick(int k) => k == 1 ? "one" : k == 2 ? "two" : "many:" + k;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Twice(int k) => k == 4 ? 8 : k * 2;

    static void Main(string[] args)
    {
        Console.WriteLine("direct " + Pick(1) + " " + Twice(4));
        Func<int, string> f = Pick;
        Func<int, int> g = Twice;
        Console.WriteLine("delegate " + f(2 + args.Length) + " " + f(7 + args.Length) + " " + g(5 + args.Length));
    }
}
