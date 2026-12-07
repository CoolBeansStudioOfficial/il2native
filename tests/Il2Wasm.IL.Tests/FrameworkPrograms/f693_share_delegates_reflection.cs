// Shared instances reached indirectly (docs/design/SHIFT-4.md 2.4, piece D): delegates to instance and static methods of several
// instances (each its own stub, so Method.Name, Target and equality are the instance's), virtual and interface calls, and calls
// by reflection (MethodInfo.Invoke, MakeGenericMethod to an instance the program makes) all run the shared body for their instance.
using System;
using System.Collections.Generic;
using System.Reflection;

public sealed class A { } public sealed class B { } public sealed class C { }
public interface IShow { string Show(int n); }
public class Shelf<T> : IShow where T : class, new()
{
    public List<T> Items = new();
    public virtual string Show(int n) { for (int i = 0; i < n; i++) Items.Add(new T()); return typeof(T).Name + ":" + Items.Count; }
    public static string Make(int n) => new Shelf<T>().Show(n);
}
public sealed class Special<T> : Shelf<T> where T : class, new() { public override string Show(int n) => "special " + base.Show(n + 1); }

public static class Gen
{
    public static string Of<T>(int n) where T : class, new() => Shelf<T>.Make(n) + "/" + typeof(T).Name;
}

static class Program
{
    static void Main()
    {
        Func<int, string>[] fs = { new Shelf<A>().Show, new Shelf<B>().Show, Shelf<C>.Make, new Special<A>().Show, Gen.Of<B> };
        foreach (var f in fs) Console.WriteLine(f(2) + " " + f.Method.Name + " " + (f.Target?.GetType().Name ?? "static"));
        Console.WriteLine(fs[0].Equals(fs[1]) + " " + (fs[0].Method == fs[1].Method) + " " + (fs[0].Method.DeclaringType == typeof(Shelf<A>)));
        IShow[] shows = { new Shelf<C>(), new Special<B>(), new Shelf<A>() };
        foreach (var s in shows) Console.WriteLine(s.Show(1));
        var of = typeof(Gen).GetMethod("Of")!;
        // (over instances the program makes: shared canonical code over a type made only at run time is pieces A/B's)
        foreach (var t in new[] { typeof(B), typeof(B) }) Console.WriteLine(of.MakeGenericMethod(t).Invoke(null, new object[] { 3 }));
        Console.WriteLine(typeof(Shelf<B>).GetMethod("Make")!.Invoke(null, new object[] { 4 }));
    }
}
