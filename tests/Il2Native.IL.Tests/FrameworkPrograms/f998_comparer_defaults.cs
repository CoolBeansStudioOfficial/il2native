// EqualityComparer<T>.Default set by its static constructor (EqualityComparer.Mono.cs), which the compiler runs at compile
// time (Preinit, with the Generics intrinsics over a known T: IsNullable, IsEnum, Implements, New): the comparer is data of
// one exact type, and a call through it (a readonly static's one possible target, GuardedDevirt's static guard) goes
// straight to that type's method. Every kind of T the constructor tells apart: a number, a string, an enum, a nullable, a
// struct and a class that are IEquatable, a class that only overrides Equals, object; and a dictionary keyed by each.
using System;
using System.Collections.Generic;

enum Color : byte { Red, Green, Blue }
struct Pt : IEquatable<Pt> { public int X, Y; public bool Equals(Pt o) => X == o.X && Y == o.Y; public override int GetHashCode() => X * 31 + Y; }
sealed class Name : IEquatable<Name> { public string S = ""; public bool Equals(Name? o) => o != null && o.S == S; public override bool Equals(object? o) => Equals(o as Name); public override int GetHashCode() => S.Length; }
class Loose { public int K; public override bool Equals(object? o) => o is Loose l && l.K % 10 == K % 10; public override int GetHashCode() => K % 10; }

static class P
{
    static string Check<T>(T a, T b, T c)
    {
        var d = EqualityComparer<T>.Default;
        return (d.Equals(a, b) ? "=" : "!") + (d.Equals(a, c) ? "=" : "!") + (d.GetHashCode(a!) == d.GetHashCode(b!) ? "h" : "-") + " ";
    }

    static int Keys<T>(params T[] items) where T : notnull
    {
        var m = new Dictionary<T, int>();
        foreach (var x in items) m[x] = m.TryGetValue(x, out var n) ? n + 1 : 1;
        return m.Count * 100 + m[items[0]];
    }

    static void Main()
    {
        Console.Write(Check(5, 5, 6));
        Console.Write(Check("ab", "a" + "b".ToString(), "ac"));
        Console.Write(Check(Color.Green, Color.Green, Color.Blue));
        Console.Write(Check<int?>(3, 3, null));
        Console.Write(Check(new Pt { X = 1, Y = 2 }, new Pt { X = 1, Y = 2 }, new Pt { X = 2, Y = 1 }));
        Console.Write(Check(new Name { S = "x" }, new Name { S = "x" }, new Name { S = "y" }));
        Console.Write(Check(new Loose { K = 3 }, new Loose { K = 13 }, new Loose { K = 4 }));
        object o = 7;
        Console.WriteLine(Check(o, (object)7, (object)8));
        Console.WriteLine(Keys(1, 2, 1, 3) + " " + Keys("a", "b", "a") + " " + Keys(Color.Red, Color.Red) + " " + Keys(new Pt { X = 1 }, new Pt { X = 1 }, new Pt { X = 2 })
            + " " + Keys(new Loose { K = 1 }, new Loose { K = 11 }) + " " + Keys(1L, 2L, 2L) + " " + Keys('a', 'b'));
    }
}
