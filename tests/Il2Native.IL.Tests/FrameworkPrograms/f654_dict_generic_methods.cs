// Generic dictionaries of generic methods over made type arguments (the context record): two different generic methods
// over the same arguments (one dictionary layout serves both), an instance generic method whose owner's arguments come
// from `this` (the dictionary keyed by the record and the exact owner), a static generic method of a made instance, and
// generic methods made by MakeGenericMethod over a type found by name.
using System;
using System.Collections.Generic;

public static class Util
{
    public static string First<U>() where U : class => typeof(U).Name + " " + new U[0].GetType().Name;
    public static string Second<V>(object o) where V : class => (o is V) + " " + typeof(List<V>).GetGenericArguments()[0].Name;
    public static string Both<A, B>() where A : class where B : class => typeof(Dictionary<A, B>).GetGenericArguments()[1].Name + typeof(A).Name;
}
public interface IRun { string Run(object o); }
public sealed class Host<T> : IRun where T : class
{
    public string Mix<U>() where U : class => typeof(T).Name + "+" + typeof(U).Name + " " + typeof(KeyValuePair<T, U>).GetGenericArguments()[1].Name;
    public static string SMix<U>() where U : class => typeof(T).Name + "*" + typeof(U).Name;
    public string Run(object o) => Util.First<T>() + " | " + Util.Second<T>(o) + " | " + Util.Both<T, Pear>() + " | " + Mix<T>() + " | " + Mix<List<T>>() + " | " + SMix<T>() + " | " + SMix<List<T>>();
}
public sealed class Apple { }
public sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        var names = new[] { "Apple", "Pear", "Apple" };
        var hosts = new List<IRun>();
        foreach (var tn in names) hosts.Add((IRun)Activator.CreateInstance(typeof(Host<>).MakeGenericType(Type.GetType(tn)!))!);
        for (int r = 0; r < 2; r++) foreach (var h in hosts) Console.WriteLine(h.Run(r == 0 ? new Apple() : new Pear()));
        foreach (var un in names)
        {
            var first = typeof(Util).GetMethod("First")!.MakeGenericMethod(Type.GetType(un)!);
            var second = typeof(Util).GetMethod("Second")!.MakeGenericMethod(Type.GetType(un)!);
            Console.WriteLine(first.Invoke(null, null) + " / " + second.Invoke(null, new object[] { new Pear() }));
        }
    }
}
