// A delegate over an INSTANCE generic method of shared code (closed over its object, with the instantiation as its hidden context), and generic methods over more than
// three type arguments (the context record is a chain), called from shared code and made by MakeGenericMethod.
using System;
using System.Collections.Generic;

sealed class Tool
{
    public string Tag = "tool";
    public string Show<U>() where U : class => Tag + ":" + typeof(U).Name;
    public static string Five<A, B, C, D, E>() where A : class where B : class where C : class where D : class where E : class
        => typeof(A).Name + typeof(B).Name + typeof(C).Name + typeof(D).Name + typeof(E).Name;
}
sealed class Maker<T> where T : class
{
    readonly Tool _tool = new Tool();
    public Func<string> Delegate() => _tool.Show<T>;
    public string Many() => Tool.Five<T, string, T, object, T>();
}
sealed class Apple { }
sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        var types = new List<Type>();
        var objs = new List<object>();
        foreach (var name in new[] { "Apple", "Pear" })
        {
            var t = typeof(Maker<>).MakeGenericType(Type.GetType(name)!);
            types.Add(t);
            objs.Add(Activator.CreateInstance(t)!);
        }
        var d0 = (Func<string>)types[0].GetMethod("Delegate")!.Invoke(objs[0], null)!;
        var d0b = (Func<string>)types[0].GetMethod("Delegate")!.Invoke(objs[0], null)!;
        var d1 = (Func<string>)types[1].GetMethod("Delegate")!.Invoke(objs[1], null)!;
        Console.WriteLine(d0() + " " + d1() + " " + d1() + " " + d0());
        Console.WriteLine(d0.Target!.GetType().Name + " " + d0.Equals(d0b) + " " + d0.Equals(d1) + " " + (d0.GetHashCode() == d0b.GetHashCode()));
        Console.WriteLine(types[0].GetMethod("Many")!.Invoke(objs[0], null) + " " + types[1].GetMethod("Many")!.Invoke(objs[1], null));
        var five = typeof(Tool).GetMethod("Five")!.MakeGenericMethod(Type.GetType("Apple")!, Type.GetType("Pear")!, Type.GetType("Apple")!, typeof(object), Type.GetType("Pear")!);
        Console.WriteLine(five.Invoke(null, null));
    }
}
