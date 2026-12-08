// What a shared body knows of its exact instance (docs/design/SHIFT-4.md 2.4, piece D): typeof(T), GetType(), default(T) == null,
// is/as casts to T and to List<T>, arrays of T, ToString of generic types, EqualityComparer<T>.Default and Comparer<T>.Default by
// type name: each instance answers for its own arguments, as .NET does, although the instances share one body.
using System;
using System.Collections.Generic;

public sealed class A { public override string ToString() => "a"; }
public sealed class B { public override string ToString() => "b"; }
public class Base { } public sealed class Derived : Base { }

public sealed class Pair<T, U> where T : class where U : class
{
    public T First; public U Second;
    public string Describe(object probe)
    {
        var arr = new T[2]; var list = new List<T>();
        return typeof(T).Name + "," + typeof(U).Name + " " + GetType().Name + "<" + string.Join(",", GetType().GetGenericArguments() is var g ? Array.ConvertAll(g, x => x.Name) : null) + ">"
            + " " + (probe is T) + " " + (probe as U != null) + " " + (probe is List<T>) + " " + arr.GetType().Name + " " + list.GetType().Name
            + " " + (default(T) == null) + " " + EqualityComparer<T>.Default.GetType().Name + " " + Comparer<U>.Default.GetType().Name
            + " " + (First?.ToString() ?? "null") + (Second?.ToString() ?? "null");
    }
}

static class Program
{
    static string M<T>(T x) where T : class => typeof(T).FullName + " " + (x?.GetType().Name ?? "null") + " " + new List<T> { x }.Count;

    static void Main()
    {
        Console.WriteLine(new Pair<A, B> { First = new A() }.Describe(new A()));
        Console.WriteLine(new Pair<B, A> { Second = new A() }.Describe(new A()));
        Console.WriteLine(new Pair<Base, Derived>().Describe(new Derived()));
        Console.WriteLine(new Pair<string, object> { First = "s", Second = 1 }.Describe(new List<string>()));
        Console.WriteLine(new Pair<Derived, string>().Describe("x"));
        Console.WriteLine(M<Base>(new Derived()) + " | " + M<A>(null) + " | " + M<object>("o") + " | " + M<string>("s"));
    }
}
