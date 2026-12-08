// Generic dictionaries behind delegates of shared code: a delegate to a static method of a made instance and to an
// instance generic method over a made argument, each called after other instances ran the same code.
using System;
using System.Collections.Generic;

public static class Make<T> where T : class
{
    public static string Name() => typeof(T).Name + "/" + new T[0].GetType().Name;
}
public interface IHolder { Func<string> Static(); Func<string> Generic(); Func<string> Listed(); }
public sealed class Holder<T> : IHolder where T : class
{
    public string Pair<U>() where U : class => typeof(T).Name + "&" + typeof(U).Name;
    public Func<string> Static() => Make<T>.Name;
    public Func<string> Generic() => Pair<T>;
    public Func<string> Listed() => Pair<List<T>>;
}
public sealed class Apple { }
public sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        var fs = new List<Func<string>>();
        foreach (var tn in new[] { "Apple", "Pear" })
        {
            var h = (IHolder)Activator.CreateInstance(typeof(Holder<>).MakeGenericType(Type.GetType(tn)!))!;
            fs.Add(h.Static()); fs.Add(h.Generic()); fs.Add(h.Listed());
        }
        for (int r = 0; r < 2; r++) foreach (var f in fs) Console.Write(f() + " ");
        Console.WriteLine();
    }
}
