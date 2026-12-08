// The dataflow engine's dispatch facts (Reach/Dataflow/TypeSets.cs): a dispatched method's arguments are the values its
// slot's recorded calls pass, but only while every dispatch of the slot is a recorded call; a ldvirtftn of the slot (a
// delegate bound to a virtual method) may pass anything, so the arguments become unknown.
// IL2NATIVE_DISPATCH_FACTS_BREAK=1 (the rule broken: a ldvirtftn does not count) folds Describe's argument to the virtual
// calls' constant, so the delegate's calls take the same branch: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

class Base { public virtual string Describe(int k) => k == 1 ? "base one" : "base " + k; }
sealed class Derived : Base { public override string Describe(int k) => k == 1 ? "derived one" : "derived " + k; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Base Make(int i) => i % 2 == 0 ? new Base() : new Derived();

    static void Main(string[] args)
    {
        Base a = Make(args.Length), b = Make(1 + args.Length);
        Console.WriteLine(a.Describe(1) + ", " + b.Describe(1));
        Func<int, string> f = b.Describe;
        Func<int, string> g = a.Describe;
        Console.WriteLine(f(5 + args.Length) + ", " + g(9 + args.Length));
    }
}
