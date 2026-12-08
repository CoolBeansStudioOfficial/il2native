// live: 0
// A rank-1 array that is not a vector (T[*], lower bounds) in the rank-generic template case (lead 2026-12-06 203901): with other ranks made, the
// template of rank 1 shares the one case. Made with a lower bound and by MakeArrayType(1); its name, bounds, element access, errors outside the
// bounds, a copy into a vector and back (Array.Copy between a vector and a T[*]: positions from each one's lower bound), Clear, Clone; the elements close a cycle.
using System;

public sealed class Cell
{
    public static int Finalized;
    public object? Owner;
    public int Id;
    ~Cell() { Finalized++; }
    public override string ToString() => "c" + Id;
}

static class Program
{
    static void Try(string what, Func<object?> f)
    {
        try { Console.WriteLine(what + ": " + (f() ?? "null")); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().Name + ": " + e.Message); }
    }

    static void Run(int extra)
    {
        var t = Type.GetType("Ce" + new string('l', 2 + extra))!;
        var star = t.MakeArrayType(1);
        var a = Array.CreateInstance(t, new[] { 4 }, new[] { 10 + extra });
        Console.WriteLine(star + " " + a.GetType() + " " + (a.GetType() == star) + " " + a.Rank + " [" + a.GetLowerBound(0) + ".." + a.GetUpperBound(0) + "]");
        for (int i = 10; i < 14; i++) a.SetValue(new Cell { Id = i, Owner = a }, i);
        Try("get 12", () => a.GetValue(12));
        Try("get 9", () => a.GetValue(9));
        Try("get 14", () => a.GetValue(14));
        Try("is object[]", () => a is object[]);
        var v = new Cell[4];
        Array.Copy(a, v, 4);
        Console.WriteLine(string.Join(",", (object[])v));
        Try("clear from 1", () => { Array.Clear(a, 1, 2); return "ok"; });
        Array.Clear(a, 11, 2);
        Try("cleared 11", () => a.GetValue(11));
        Try("copy to 1", () => { Array.Copy(v, 1, a, 1, 2); return "ok"; });
        Array.Copy(v, 1, a, 11, 2);
        Try("back 11", () => a.GetValue(11));
        var c = (Array)a.Clone();
        Console.WriteLine(c.GetType() + " " + c.GetLowerBound(0) + " " + c.GetValue(13));
        // (other ranks, so every rank's template is in the one case)
        int r = 2 + extra;
        var m = Array.CreateInstance(t, new int[r + 1]);
        Console.WriteLine(m.GetType() + " " + m.Length);
        var made = Array.CreateInstanceFromArrayType(star, new[] { 2 }, new[] { -1 });
        made.SetValue(new Cell { Id = 99, Owner = made }, -1);
        Console.WriteLine(made.GetType() + " " + made.GetValue(-1) + " " + made.GetLowerBound(0));
    }

    static void Main(string[] args)
    {
        GC.KeepAlive(new Type[] { typeof(Cell) });
        Run(args.Length);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("finalized " + Cell.Finalized);
    }
}
