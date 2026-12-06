// live: 0
// The other side of c863: an array whose exact type is Fin[], filled through a view of it as object[] (a covariant
// store, key Elem(object)), must still count Fin's finalizer in the destroy of what holds it. ElementsHoldExact keeps the
// wider views of the array, filtered to what Fin admits. The finalizer writes Box.Item, so a load of Box.Item before the
// release of the holder must keep its own count across it. In .NET the finalizer runs at a collection, later: the item
// read before the release is still the program's, and its label is printed after. The output is .NET's and every object
// is freed (the leak check).
using System;

sealed class Item { public string Label; public Item(string l) { Label = l; } }
sealed class Box { public Item? Item; }
sealed class Fin
{
    public static int Ran;
    public static Box? Target;
    public int Id;
    public Fin(int id) { Id = id; }
    ~Fin() { Ran++; if (Target != null) Target.Item = null; }
}
// (sealed, and its field typed object[]: the holder's destroy reaches Fin only through the exact Fin[] stored there)
sealed class Holder { public object[]? Arr; }

static class Program
{
    static Holder? s_holder;

    static void Fill(int id)
    {
        object[] view = new Fin[2];
        view[0] = new Fin(id);         // (a covariant store: checked against Fin at run time)
        view[1] = new Fin(id + 1);
        s_holder = new Holder { Arr = view };
    }

    static int Step(Box b, int id)
    {
        var item = b.Item!;
        s_holder = null;               // (here the holder, its Fin[] and both Fins go: two finalizers run)
        int n = item.Label.Length;
        b.Item = new Item("item" + id);
        return n;
    }

    static void Main()
    {
        var b = new Box { Item = new Item("first") };
        Fin.Target = b;
        long sum = 0;
        for (int i = 0; i < 20; i++)
        {
            Fill(i * 2);
            sum += Step(b, i);
        }
        Fin.Target = null;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine(sum);
        Console.WriteLine(Fin.Ran);
    }
}
