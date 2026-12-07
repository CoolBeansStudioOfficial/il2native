// Values (docs/design/SHIFT-6.md 2.7, tests 772-773): a cast the whole program's facts prove. CastA's argument is only ever
// a Dog (MakeDog's return, exact), so its castclass and isinst are no test. CastB's argument is a Dog or a Cat, so its cast
// stays and throws InvalidCastException for the Cat, as in .NET.
using System;

class Animal { public virtual string Sound => "..."; }
sealed class Dog : Animal { public string Name = "rex"; public override string Sound => "woof"; }
sealed class Cat : Animal { public override string Sound => "meow"; }

static class Program
{
    static int s_made;
    static Animal MakeDog() { s_made++; return new Dog(); }
    static Animal MakeAny(int k) { s_made++; return k == 0 ? new Dog() : new Cat(); }

    static string CastA(Animal a) { var d = (Dog)a; return d.Name + (a is Dog ? " is a dog" : " is not"); }
    static string CastB(Animal a) => ((Dog)a).Name;

    static void Main(string[] args)
    {
        Console.WriteLine(CastA(MakeDog()));
        Console.WriteLine(CastA(MakeDog()).Length);
        Console.WriteLine(CastB(MakeAny(args.Length)));
        try { Console.WriteLine(CastB(MakeAny(args.Length + 1))); }
        catch (InvalidCastException) { Console.WriteLine("caught InvalidCastException"); }
        Console.WriteLine("made " + s_made);
    }
}
