// Constant propagation (Reach/Sccp.cs, the dataflow engine's cast facts): a cast of a value whose type is known (an
// exact type, or null or that type) is proven, its test left out, only when that type converts to the cast's target.
// IL2NATIVE_CAST_FACTS_BREAK=1 (the rule broken: any typed value's cast is proven) leaves out tests that fail, so a
// boxed int passes as a string and the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

class Animal { public virtual string Name => "animal"; }
sealed class Dog : Animal { public override string Name => "dog"; }
sealed class Cat : Animal { public override string Name => "cat"; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Kind(object o) => o is string ? "string" : o is IComparable ? "comparable" : "other";

    static void Main(string[] args)
    {
        object boxed = 41 + args.Length;
        // (a boxed int: is string fails, is IComparable holds)
        Console.WriteLine("boxed " + (boxed is string) + " " + (boxed is IComparable) + " " + (boxed as string ?? "null"));
        Animal a = new Dog();
        Console.WriteLine("dog " + (a is Cat) + " " + (a is Dog) + " " + ((a as Cat)?.Name ?? "none"));
        Console.WriteLine("kind " + Kind(boxed) + " " + Kind("s") + " " + Kind(a));
        try { var c = (Cat)a; Console.WriteLine("cast " + c.Name); }
        catch (InvalidCastException) { Console.WriteLine("cast threw"); }
    }
}
