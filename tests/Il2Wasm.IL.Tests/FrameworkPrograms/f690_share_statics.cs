// Shared bodies keep each exact instance's own statics (docs/design/SHIFT-4.md 2.4, piece D): Counter<A>.Count and Counter<B>.Count
// are different fields, each type's static constructor runs once and in .NET's order, thread statics and static readonly values
// stay per instance, although the methods that use them are one body (their addresses and type ids are its hidden parameters).
using System;
using System.Collections.Generic;

public sealed class A { } public sealed class B { } public sealed class C { }

public static class Log { public static readonly List<string> Lines = new(); }

public static class Counter<T> where T : class
{
    public static int Count;
    public static readonly string Name;
    [ThreadStatic] public static int PerThread;
    static Counter() { Name = typeof(T).Name + "#" + Log.Lines.Count; Log.Lines.Add("cctor " + typeof(T).Name); }
    public static int Bump(int by) { Count += by; PerThread++; return Count * 10 + PerThread; }
}

public sealed class Box<T> where T : class
{
    static int s_made;
    public readonly int Serial;
    public Box() { Serial = ++s_made; }
    public static int Made => s_made;
}

static class Program
{
    static string Use<T>(int n) where T : class
    {
        int last = 0;
        for (int i = 0; i < n; i++) last = Counter<T>.Bump(i + 1);
        var boxes = new List<Box<T>>(); for (int i = 0; i < n; i++) boxes.Add(new Box<T>());
        return Counter<T>.Name + " " + Counter<T>.Count + " " + last + " " + Box<T>.Made + " " + boxes[^1].Serial;
    }

    static void Main()
    {
        Console.WriteLine(Use<B>(3));
        Console.WriteLine(Use<A>(1));
        Console.WriteLine(Use<C>(4));
        Console.WriteLine(Use<B>(2));
        Console.WriteLine(Use<string>(2));
        Console.WriteLine(string.Join(", ", Log.Lines));
        Console.WriteLine(Counter<A>.Count + " " + Counter<B>.Count + " " + Counter<C>.Count + " " + Counter<string>.Count);
    }
}
