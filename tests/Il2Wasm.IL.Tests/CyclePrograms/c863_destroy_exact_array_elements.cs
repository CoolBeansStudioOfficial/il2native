// live: 0
// A destroy's effects read an array's elements by its exact type (Solver.HeldTypes: ElementsHoldExact). A string[] can
// hold only strings: stelem checks covariance. So the release of an owner of a string[] runs no finalizer, even while an
// object[] elsewhere holds a finalizable object (before, the string[]'s elements were read as every reference array's,
// and the owner's destroy took on that finalizer's effects). A field loaded before such a release can be used after it.
// The output is .NET's and every object is freed (the leak check).
using System;

sealed class Fin { public static int Ran; public int Id; public Fin(int id) { Id = id; } ~Fin() { Ran++; } }
sealed class Names { public string[] All; public Names(int n) { All = new string[n]; for (int i = 0; i < n; i++) All[i] = "n" + (n * 10 + i); } }
sealed class Item { public string Label; public Item(string l) { Label = l; } }
sealed class Box { public Item Item = new Item("first"); public Names? Names; }

static class Program
{
    // (an object[] holding a finalizable object: a reference array's elements, which a string[]'s must not join)
    static object[]? s_others = new object[4];

    static int Use(Box b, int n)
    {
        var item = b.Item;
        b.Names = new Names(n);       // (the release of the Names that was there: its string[] and its strings)
        return item.Label.Length + b.Names.All[n - 1].Length;
    }

    static void Main()
    {
        for (int i = 0; i < 4; i++) s_others![i] = i % 2 == 0 ? new Fin(i) : "s" + i;
        var b = new Box();
        long sum = 0;
        for (int i = 1; i < 40; i++)
        {
            sum += Use(b, 1 + i % 5);
            if (i % 10 == 0) b.Item = new Item("item" + i);
        }
        Console.WriteLine(sum);
        Console.WriteLine(b.Item.Label);
        Console.WriteLine(((Fin)s_others![2]).Id);
        // (the Fins go now, so none is left at the end)
        s_others = null;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine(Fin.Ran);
    }
}
