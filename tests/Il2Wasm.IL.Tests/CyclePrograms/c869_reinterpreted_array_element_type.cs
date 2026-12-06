// live: 0
// An element of an exact Item[] that holds a Fin (a subclass of Item), stored through raw data read as a reference
// (c867's route: no covariance check), read back as object. The type sets' read of an exact array's elements
// (TypeSets.ReadElemsExact) feeds code generation (devirtualization, cast and type-check removal, type switches), so it
// must keep Fin: `x is Fin` holds and the virtual call lands in Fin's override, as in .NET. The output is .NET's and every
// object is freed (the leak check).
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

class Item { public string Label; public Item(string l) { Label = l; } public override string ToString() => "item " + Label; }
sealed class Fin : Item { public int Id; public Fin(int id) : base("fin") { Id = id; } public override string ToString() => "fin " + Id; }

static class Program
{
    static Item[] Make(int id)
    {
        var items = new Item[3];
        items[0] = new Item("a" + id);
        ref byte data = ref MemoryMarshal.GetArrayDataReference((Array)items);
        Unsafe.As<byte, object>(ref Unsafe.Add(ref data, IntPtr.Size)) = new Fin(id);
        items[2] = new Item("c" + id);
        return items;
    }

    static string Describe(object x) => x is Fin f ? "fin " + f.Id : x is Item i ? "item " + i.Label : "other";

    static void Main()
    {
        for (int k = 0; k < 3; k++)
        {
            var items = Make(k);
            for (int i = 0; i < items.Length; i++)
            {
                object x = items[i];
                if (x is Fin f) Console.WriteLine("fin");
                Console.WriteLine(Describe(x) + " / " + x.ToString() + " / " + x.GetType().Name);
            }
        }
    }
}
