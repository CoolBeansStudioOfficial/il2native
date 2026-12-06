// Generic dictionaries of shared generic structs (the record of the struct's arguments in the context): a list of a
// struct over a made argument, its enumerator and a span over a made array, for two made instances in turn.
using System;
using System.Collections.Generic;

public struct Box<T> where T : class
{
    public T? Value;
    public string Kind() => typeof(T).Name + (Value is T ? "!" : "?");
}
public interface IUse { string Run(object o, int n); }
public sealed class Use<T> : IUse where T : class
{
    public string Run(object o, int n)
    {
        var list = new List<Box<T>>();
        for (int i = 0; i < n; i++) list.Add(new Box<T> { Value = o as T });
        string s = "";
        foreach (var b in list) s += b.Kind();
        var arr = new T[n];
        Span<T> span = arr;
        return s + " " + span.Length + " " + list.ToArray().GetType().Name;
    }
}
public sealed class Apple { }
public sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        var a = (IUse)Activator.CreateInstance(typeof(Use<>).MakeGenericType(Type.GetType("Apple")!))!;
        var p = (IUse)Activator.CreateInstance(typeof(Use<>).MakeGenericType(Type.GetType("Pear")!))!;
        for (int i = 1; i < 4; i++) Console.WriteLine(a.Run(new Apple(), i) + " | " + p.Run(new Apple(), i));
    }
}
