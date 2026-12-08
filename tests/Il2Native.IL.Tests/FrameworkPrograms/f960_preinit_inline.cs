// The IR inliner (Ir/Inline.cs) and static constructors: a call that runs a static constructor check (a static method of
// a class with a .cctor and no beforefieldinit) keeps it when inlined, unless the .cctor ran at compile time (preinit),
// where there is nothing left to run.
// IL2NATIVE_PREINIT_INLINE_BREAK=1 (the rule broken: every type counts as preinitialized) drops the check of a .cctor
// that writes to the console: the module no longer runs as .NET does.
using System;

static class Noisy
{
    public static int Base;
    static Noisy() { Console.WriteLine("cctor ran"); Base = 40; }
    public static int Get(int k) => k + 2;
}

static class P
{
    static void Main(string[] args)
    {
        Console.WriteLine("before");
        int v = Noisy.Get(args.Length);
        Console.WriteLine("got " + v);
        Console.WriteLine("base " + Noisy.Base);
    }
}
