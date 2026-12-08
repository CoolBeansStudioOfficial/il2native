// Program facts (Reach/ProgramFacts.cs): a virtual call's value is the value every implementation over the constructed
// types has: the same constant in all of them is that constant; two different ones are no constant.
// IL2NATIVE_DEVIRT_VALUES_BREAK=1 (the rule broken: the first implementation's value is the call's) folds the branches
// on Sides to one shape's count: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

abstract class Shape { public abstract int Sides { get; } public virtual int Dim => 2; }
sealed class Tri : Shape { public override int Sides => 3; }
sealed class Quad : Shape { public override int Sides => 4; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Kind(Shape s) => (s.Sides == 3 ? "tri" : s.Sides == 4 ? "quad" : "?") + s.Dim;

    static void Main(string[] args)
    {
        Shape[] all = [new Tri(), new Quad(), new Tri()];
        foreach (var s in all) Console.WriteLine(Kind(s));
        Console.WriteLine(Kind(all[1 + args.Length]));
    }
}
