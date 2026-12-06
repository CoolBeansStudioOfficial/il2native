// live: 0
// A cycle closed only through a store with no covariance check: Holder -> Item[] -> (a Fin, a subclass of Item with a
// finalizer, stored through the reinterpreted array's data, c865's route) -> Holder. No GC: the cycle groups
// (Memory/Groups.cs) must see that an Item[] can hold a Fin, through the exact read of its elements (TokElementsHoldExact),
// or the cycle is never freed and its finalizer never runs, where .NET's runs at the collection. The output is .NET's,
// the finalizer's line included, and every object is freed (the leak check).
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

class Item { public string Label; public Item(string l) { Label = l; } }
sealed class Holder { public Item[]? Items; public int Id; }
sealed class Fin : Item
{
    public static int Ran;
    public Holder? Back;
    public int Id;
    public Fin(int id) : base("fin") { Id = id; }
    ~Fin() { Ran++; Console.WriteLine("finalized " + Id + " holder " + (Back == null ? -1 : Back.Id)); }
}

static class Program
{
    static void Make(int id)
    {
        var h = new Holder { Id = id };
        var items = new Item[2];
        items[0] = new Item("a" + id);
        var fin = new Fin(id) { Back = h };
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Unsafe.As<object[]>(items)), 1) = fin;
        h.Items = items;
        // (here the last outside reference goes: the cycle holds itself)
    }

    static void Main()
    {
        Make(7);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Console.WriteLine("ran " + Fin.Ran);
    }
}
