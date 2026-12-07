// Arrays that are not vectors in the program's own code (shift 4 piece C, docs/design/SHIFT-4.md 2.3; the layout with lower bounds and an exact
// id word, Lower/MdArrays.cs): md arrays of primitives and of the program's structs (with references inside), ranks 2 and 3, Array.CreateInstance
// of them with lower bounds (Array.CreateInstance(typeof(int), lengths, bounds) and through the int[] overload), GetValue / SetValue, Clone,
// Array.Copy, enumeration, and the errors.
using System;
using System.Collections.Generic;

public struct Cell { public int X; public string? Tag; public override string ToString() => X + ":" + (Tag ?? "-"); }

static class Program
{
    static void Show(Array a)
    {
        var s = a.GetType() + " rank " + a.Rank + " length " + a.Length + " :";
        for (int d = 0; d < a.Rank; d++) s += " [" + a.GetLowerBound(d) + ".." + a.GetUpperBound(d) + "]";
        Console.WriteLine(s);
    }

    static void Try(string what, Func<object?> f)
    {
        try { var r = f(); Console.WriteLine(what + ": " + (r ?? "null")); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().Name + ": " + e.Message); }
    }

    static void Main(string[] args)
    {
        var g = new int[3, 4];
        for (int i = 0; i < 3; i++) for (int j = 0; j < 4; j++) g[i, j] = i * 10 + j;
        Show(g);
        Console.WriteLine(g[2, 3] + " " + g.GetValue(1, 2) + " " + g.GetLength(1));
        var gc = (int[,])g.Clone();
        gc[0, 0] = 99;
        Console.WriteLine(g[0, 0] + " " + gc[0, 0] + " " + gc[2, 1]);
        int sum = 0; foreach (int x in g) sum += x; Console.WriteLine("sum " + sum);

        var cells = new Cell[2, 2];
        cells[1, 0] = new Cell { X = 5, Tag = "five" + args.Length };
        Console.WriteLine(cells[1, 0] + " " + cells[0, 1] + " " + cells.GetValue(1, 0));
        cells.SetValue(new Cell { X = 6, Tag = "six" }, 0, 1);
        var cc = (Cell[,])cells.Clone();
        cells[0, 1].Tag = null;
        Console.WriteLine(cc[0, 1] + " " + cells[0, 1]);
        Try("SetValue a string into Cell[,]", () => { cells.SetValue("x", 0, 0); return "set"; });

        var bounded = Array.CreateInstance(typeof(int), new[] { 3, 2 }, new[] { 1990, -1 });
        Show(bounded);
        bounded.SetValue(7, 1992, 0);
        Console.WriteLine(bounded.GetValue(1992, 0) + " " + ((int[,])bounded)[1992, 0]);
        Try("bounded[1989, 0]", () => ((int[,])bounded)[1989, 0]);
        Try("bounded GetValue(1993, -1)", () => bounded.GetValue(1993, -1));
        var star = Array.CreateInstance(typeof(double), new[] { 2 }, new[] { 5 });
        Show(star);
        star.SetValue(2.5, 6);
        Console.WriteLine(star.GetValue(6) + " " + (star is double[] ? "vector" : "not a vector"));

        var three = Array.CreateInstance(typeof(string), new[] { 2, 1, 2 });
        Show(three);
        three.SetValue("x" + args.Length, new[] { 1, 0, 1 });
        Console.WriteLine(three.GetValue(new[] { 1, 0, 1 }) + " " + (three.GetValue(new[] { 0, 0, 0 }) ?? "null"));
        var cube = Array.CreateInstance(typeof(Cell), 2, 2, 2);
        cube.SetValue(new Cell { X = 1, Tag = "c" }, 1, 1, 1);
        Show(cube);
        Console.WriteLine(cube.GetValue(1, 1, 1));

        var dst = new int[3, 4];
        Array.Copy(g, dst, 12);
        Console.WriteLine(dst[2, 3]);
        Array.Copy(g, 4, dst, 0, 4);
        Console.WriteLine(dst[0, 0] + " " + dst[0, 3]);
        Try("copy int[,] into long[,]", () => { Array.Copy(g, new long[3, 4], 12); return "copied"; });
        Try("copy too many", () => { Array.Copy(g, dst, 13); return "copied"; });
        Try("vector copy too many", () => { Array.Copy(new int[12], new int[12], 13); return "copied"; });
        Try("vector copy past the destination", () => { Array.Copy(new int[12], 5, new int[12], 6, 7); return "copied"; });
        Try("vector copy from -1", () => { Array.Copy(new int[12], -1, new int[12], 0, 1); return "copied"; });
        var bdst = Array.CreateInstance(typeof(int), new[] { 3, 2 }, new[] { 1990, -1 });
        Array.Copy(bounded, 1991 * 0 + bounded.GetLowerBound(0), bdst, bdst.GetLowerBound(0), 6);
        Console.WriteLine(bdst.GetValue(1992, 0));
        Try("bounded copy below the bound", () => { Array.Copy(bounded, 1989, bdst, 1990, 1); return "copied"; });
        Try("new int[-1, 2]", () => new int[-1 + args.Length, 2]);
        Try("CreateInstance(int, 2, -3)", () => Array.CreateInstance(typeof(int), 2, -3));

        var list = new List<string>();
        foreach (Cell c in cells) list.Add(c.ToString());
        Console.WriteLine(string.Join(" ", list));
    }
}
