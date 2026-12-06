// `new T[n, m]` and `new T[n, m, k]` in shared code over a class made at run time (shift 4 piece C, docs/design/SHIFT-4.md 2.3): the arrays have
// the exact type (GetType, `is`, casts in shared and in exact code), their elements are stored and read in shared code, cloned, enumerated and
// released; out-of-range indices throw .NET's exception in shared code too.
using System;
using System.Collections.Generic;

public sealed class Pear { public int N; public override string ToString() => "pear" + N; }
public sealed class Plum { }

public interface IGrid
{
    void Make(int n, int m);
    object Cells { get; }
    object Get(int i, int j);
    bool IsMine(object o);
    object Cube(int n);
    int Count();
}

public sealed class Grid<T> : IGrid where T : class
{
    T[,] _cells = null!;
    public void Make(int n, int m) => _cells = new T[n, m];
    public object Cells => _cells;
    public object Get(int i, int j) => _cells[i, j];
    public bool IsMine(object o) => o is T[,];
    public object Cube(int n) => new T[n, n, n];
    public int Count() { int c = 0; foreach (var x in _cells) if (x != null) c++; return c; }
}

static class Program
{
    static void Try(string what, Action f)
    {
        try { f(); Console.WriteLine(what + ": ok"); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().Name + ": " + e.Message); }
    }

    static void Main(string[] args)
    {
        GC.KeepAlive(new Type[] { typeof(Pear), typeof(Plum) });
        var t = Type.GetType("Pe" + new string('a', 1 + args.Length) + "r")!;
        var g = (IGrid)Activator.CreateInstance(typeof(Grid<>).MakeGenericType(t))!;
        g.Make(2, 3);
        object cells = g.Cells;
        Console.WriteLine(cells.GetType() + " " + ((Array)cells).Rank + " " + ((Array)cells).Length);
        for (int i = 0; i < 2; i++) for (int j = 0; j < 3; j++) ((Array)cells).SetValue(new Pear { N = i * 3 + j }, i, j);
        Console.WriteLine(((Array)cells).GetValue(1, 2) + " " + g.Count());
        Console.WriteLine("is Pear[,] " + (cells is Pear[,]) + ", is object[,] " + (cells is object[,]) + ", is Plum[,] " + (cells is Plum[,]) + ", is Pear[] " + (cells is Pear[]));
        Console.WriteLine("shared is T[,] " + g.IsMine(cells) + " " + g.IsMine(new Plum[1, 1]) + " " + g.IsMine(new object[1, 1]));
        var typed = (Pear[,])cells;
        Console.WriteLine(typed[0, 1] + " " + typed.GetLength(1));
        Try("cast to Plum[,]", () => { var x = (Plum[,])cells; });
        Try("shared index (2, 0)", () => g.Get(2, 0));
        Try("shared index (0, 3)", () => g.Get(0, 3));
        object cube = g.Cube(2);
        Console.WriteLine(cube.GetType() + " " + ((Array)cube).Length);
        var copy = (Array)((Array)cells).Clone();
        Console.WriteLine(copy.GetType() + " " + copy.GetValue(1, 1) + " " + ReferenceEquals(copy.GetValue(1, 1), ((Array)cells).GetValue(1, 1)));
        var list = new List<string>();
        foreach (var x in (Array)cells) list.Add(x!.ToString()!);
        Console.WriteLine(string.Join(",", list));
        for (int k = 0; k < 1000; k++) { var h = (IGrid)Activator.CreateInstance(typeof(Grid<>).MakeGenericType(t))!; h.Make(3, 3); GC.KeepAlive(h); }
        Console.WriteLine("done");
    }
}
