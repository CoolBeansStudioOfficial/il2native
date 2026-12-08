// Activator.CreateInstance(Type, params object[]) keeps the public constructors of the type that flows into it (its [DynamicallyAccessedMembers(PublicConstructors)] annotation, as ILLink
// and NativeAOT honour), and CreateInstance(Type, bool nonPublic) the non-public ones too: a type named by typeof, and one found by a constant name, are made without any other use of them.
using System;

sealed class Place { public string Name; public Place(string n) { Name = n; } }
sealed class Quiet { public int V; Quiet() { V = 42; } }
sealed class Named { public string Tag; public Named(string t, int n) { Tag = t + n; } }

static class Program
{
    static void Main()
    {
        var place = (Place)Activator.CreateInstance(typeof(Place), "typeof")!;
        Console.WriteLine(place.Name);
        var quiet = (Quiet)Activator.CreateInstance(typeof(Quiet), true)!;
        Console.WriteLine(quiet.V);
        var named = (Named)Activator.CreateInstance(Type.GetType("Named")!, "n", 7)!;
        Console.WriteLine(named.Tag);
    }
}
