// Program facts (Reach/ProgramFacts.cs): GetType() of an object of a known exact type is that type's Type object, and
// FullName, Name and Namespace of a plain type's Type object fold to the text .NET's RuntimeType gives: the namespace,
// the containing types joined with '+', the name.
// IL2NATIVE_TYPE_OBJECTS_BREAK=1 (the rule broken: a nested type joined with '.') folds a nested type's FullName to
// text RuntimeType never gives: the module no longer runs as .NET does.
using System;

namespace Outer.Space
{
    class Ship { public sealed class Engine { } }
}

static class P
{
    static void Main(string[] args)
    {
        var e = new Outer.Space.Ship.Engine();
        Console.WriteLine(e.GetType().FullName + " " + e.GetType().Name + " " + e.GetType().Namespace);
        Console.WriteLine(typeof(Outer.Space.Ship).FullName + " " + typeof(Outer.Space.Ship.Engine).FullName);
        Console.WriteLine((e.GetType().FullName == "Outer.Space.Ship+Engine") + " " + args.Length);
    }
}
