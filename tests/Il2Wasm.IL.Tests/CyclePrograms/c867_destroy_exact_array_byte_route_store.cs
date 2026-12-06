// live: 0
// c865 by the byte-typed route, with no array-typed Unsafe.As: the array's data as a ref byte
// (MemoryMarshal.GetArrayDataReference((Array)items)), then Unsafe.Add and Unsafe.As<byte, object> to store a Fin into an
// element of an Item[] whose declared and exact type is Item[]. The store goes around stelem's covariance check, so the
// destroy of the Item[]'s holder must count Fin's finalizer, which writes Box.Item: the load of Box.Item before the
// holder's release keeps its own count across it. The output is .NET's and every object is freed (the leak check).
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
// (sealed, its field an Item[]: only the byte-typed store puts a Fin below it)
sealed class Holder { public Item[]? Items; }

static class Program
{
    static Holder? s_holder;

    static void Fill(int id)
    {
        var items = new Item[3];
        items[0] = new Item("a" + id);
        ref byte data = ref MemoryMarshal.GetArrayDataReference((Array)items);
        Unsafe.As<byte, object>(ref Unsafe.Add(ref data, IntPtr.Size)) = new Fin(id);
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
