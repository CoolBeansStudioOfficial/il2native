// Shift 4 (D3): a virtual call in shared canonical code over a type made only at run time. Gen.Of<A> exists only through
// MakeGenericMethod, so Shelf<A> is never named by the program; its Show(int) runs as the canonical body Shelf<__Canon>.Show,
// called virtually from Shelf<T>.Make. The same for an interface call (IShow.Show on a Shelf<A>) and for an override in a
// derived made type (Tray<A> : Shelf<A>), called through the base's slot.
using System;
using System.Collections.Generic;
using System.Reflection;

public class A { }
public class B { }
public class C { }

public interface IShow { string Show(int n); }

public class Shelf<T> : IShow where T : class, new()
{
    public List<T> Items = new();
    public virtual string Show(int n) { for (int i = 0; i < n; i++) Items.Add(new T()); return typeof(T).Name + ":" + Items.Count; }
    public static string Make(int n) => new Shelf<T>().Show(n);
    public static string MakeByInterface(int n) { IShow s = new Shelf<T>(); return s.Show(n); }
    public static string MakeDerived(int n) { Shelf<T> s = new Tray<T>(); return s.Show(n); }
}

public class Tray<T> : Shelf<T> where T : class, new()
{
    public override string Show(int n) => "tray " + base.Show(n + 1);
}

public static class Gen
{
    public static string Of<T>(int n) where T : class, new() => Shelf<T>.Make(n) + "/" + typeof(T).Name;
    public static string ByInterface<T>(int n) where T : class, new() => Shelf<T>.MakeByInterface(n);
    public static string Derived<T>(int n) where T : class, new() => Shelf<T>.MakeDerived(n);
}

static class Program
{
    static string Call(string name, Type t, int n) =>
        (string)typeof(Gen).GetMethod(name)!.MakeGenericMethod(t).Invoke(null, new object[] { n })!;

    static void Main()
    {
        Console.WriteLine(Gen.Of<B>(1));
        Console.WriteLine(Call("Of", typeof(A), 3));
        Console.WriteLine(Call("ByInterface", typeof(A), 2));
        Console.WriteLine(Call("Derived", typeof(A), 2));
        Console.WriteLine(Call("Derived", typeof(C), 0));
        Console.WriteLine(Gen.Derived<B>(1));
    }
}
