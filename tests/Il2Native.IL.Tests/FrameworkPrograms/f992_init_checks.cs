// Init checks (Opt/InitChecks.cs): a check that a type's static constructor has run is taken out where another check of
// the same type comes before it on every path. Here the first read of A.Y is on one arm of a branch only, so the read
// after the join keeps its check, and A's constructor runs at the first read whichever arm ran.
// IL2NATIVE_INIT_CHECKS_BREAK=1 (the rule broken: a check on some path into a block taken as made there) takes the
// second check out: with the arm not taken, A.Y is read before A's constructor has run.
using System;
using System.Runtime.CompilerServices;

static class A
{
    public static int Y;
    static A() { Console.WriteLine("A initialized"); Y = 7; }
}

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Use(bool first)
    {
        if (first) Console.WriteLine("first " + A.Y);
        Console.WriteLine("then " + (A.Y + 1));
    }

    static void Main(string[] args)
    {
        Use(args.Length > 100);
        Use(true);
    }
}
