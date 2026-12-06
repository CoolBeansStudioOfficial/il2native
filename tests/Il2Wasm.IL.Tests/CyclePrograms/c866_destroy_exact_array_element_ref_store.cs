// live: 0
// c865 through an element's reference instead: Unsafe.As<Item, object>(ref items[i]) = fin, where items' declared and
// exact type is Item[]. The address is the element's own (Elem(Item)), so the store writes the Item[]'s own element key,
// which ElementsHoldExact never filters: the destroy of the Item[]'s holder counts Fin's finalizer, which writes Box.Item,
// and the load of Box.Item before the holder's release keeps its own count across it. The output is .NET's and every
// object is freed (the leak check), the Fins included.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
// (sealed, its field an Item[]: only the store that skips the covariance check puts a Fin below it)
sealed class Holder { public Item[]? Items; }

static class Program
{
    static Holder? s_holder;

    static void Fill(int id)
    {
        var items = new Item[3];
        items[0] = new Item("a" + id);
        items[1] = new Item("b" + id);
        Unsafe.As<Item, object>(ref items[2]) = new Fin(id + 100);
        s_holder = new Holder { Items = items };
    }

    static int Step(Box b, int id)
    {
        var item = b.Item!;
        s_holder = null;               // (the holder, its Item[], two Items and the Fin go here: its finalizer runs)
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
            Fill(i);
            sum += Step(b, i) + i % 3;
        }
        Fin.Target = null;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine(sum);
        Console.WriteLine(Fin.Ran);
    }
}
