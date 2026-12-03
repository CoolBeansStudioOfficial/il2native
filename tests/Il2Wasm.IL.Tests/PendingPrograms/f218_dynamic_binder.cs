// `dynamic` through the C# runtime binder (SPEC 3): member access, calls, operators and conversions bound at run time on
// the metadata kept, as .NET binds them.
using System;
using System.Collections.Generic;

public sealed class Point
{
    public int X { get; set; }
    public int Y;
    public Point(int x, int y) { X = x; Y = y; }
    public int Sum() => X + Y;
    public string Describe(string prefix) => prefix + "(" + X + "," + Y + ")";
    public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y);
}

static class Program
{
    static void Main()
    {
        dynamic p = new Point(1, 2);
        Console.WriteLine(p.X + p.Y);
        p.X = 10;
        Console.WriteLine(p.Sum());
        Console.WriteLine(p.Describe("p"));
        dynamic q = p + new Point(5, 5);
        Console.WriteLine(q.Describe("q"));
        dynamic n = 40;
        Console.WriteLine(n + 2);
        dynamic s = "abc";
        Console.WriteLine(s.Length + s.ToUpper());
        dynamic list = new List<int> { 1, 2, 3 };
        list.Add(4);
        Console.WriteLine(list.Count);
        int asInt = n;
        Console.WriteLine(asInt * 2);
        try { Console.WriteLine(p.Missing); }
        catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException e) { Console.WriteLine("binder: " + e.Message); }
    }
}
