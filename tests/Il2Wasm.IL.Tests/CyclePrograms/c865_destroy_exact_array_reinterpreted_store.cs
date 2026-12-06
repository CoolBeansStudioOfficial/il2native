// live: 0
// A store that goes around stelem's covariance check, where items' declared and exact type is Item[]: through the data
// reference of the array reinterpreted as object[] (Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Unsafe.As<object[]>(
// items)), i) = fin, as CoreLib's own code reaches array data). The store writes Elem(object), and the Item[] then holds
// a Fin, which no covariant store could put there. (A plain store through the reinterpreted array, Unsafe.As<object[]>(
// items)[i] = fin, is not such a store: stelem.ref checks the array's own type, and .NET throws ArrayTypeMismatchException.)
// The exact read of an Item[]'s elements (TypeSets.ElementsHoldExact, which Solver.HeldTypes' destroy reads) keeps the
// stores of a reinterpreted view unfiltered (TypeSets.ReinterpretedView), so the destroy of the Item[]'s holder counts Fin's
// finalizer. The finalizer writes Box.Item, so the load of Box.Item before the holder's release keeps its own count across
// it. In .NET the finalizer runs at a collection, later. The output is .NET's and every object is freed (the leak check),
// the Fins included. c866 is the same through an element's reference.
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
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Unsafe.As<object[]>(items)), 1) = new Fin(id);
        items[2] = new Item("c" + id);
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
