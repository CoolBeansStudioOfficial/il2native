// Objects a static constructor made at compile time are immortal data (MEMORY-IR 2.5, owner ruling Q11): no count changes
// them, nothing frees them. The program must not be able to tell: the objects are shared and stored and dropped like any
// other, a container that dies lets go of them, an array of them is copied and cleared, a field is replaced and the old
// value released, a weak reference to one stays alive, and what code stores into one afterwards (a fresh object, a
// string) is counted and freed as usual.
using System;
using System.Collections.Generic;

sealed class Item
{
    public int Id; public string Name; public Pal Partner; public int[] Data;
    public Item(int id, string name) { Id = id; Name = name; Data = new int[] { id, id * 2 }; }
}

sealed class Pal { public string Label; public Pal(string l) { Label = l; } }

sealed class Box { public Item Held; public List<Item> Many = new List<Item>(); public object Extra; }

// a reference static that code replaces: its type stays lazy (an object kept after .NET frees it is a leak)
static class Replaced { public static Item Slot = new Item(2, "slot"); }

static class Shared
{
    public static readonly Item One = new Item(1, "one");
    public static readonly Item[] All = { new Item(10, "ten"), new Item(11, "eleven"), new Item(12, "twelve") };
    public static readonly object Gate = new object();
    public static readonly Pal Pal = new Pal("shared pal");
    public static readonly string[] Words = { "alpha", "beta" };
}

static class Program
{
    static Item Make(int i) => new Item(100 + i, "made" + i);

    static void Main()
    {
        // shared into containers that die
        for (int round = 0; round < 3; round++)
        {
            var b = new Box { Held = Shared.One };
            b.Many.Add(Shared.All[0]); b.Many.Add(Shared.All[round]); b.Many.Add(Make(round));
            b.Extra = Replaced.Slot;
            Console.WriteLine(b.Held.Name + " " + b.Many.Count + " " + b.Many[2].Name + " " + ((Item)b.Extra).Id);
        }
        Console.WriteLine(Shared.One.Name + Shared.All[2].Name + Replaced.Slot.Name);
        // fields of an immortal object replaced by counted ones, and back
        Shared.One.Partner = new Pal("p1");
        Shared.One.Partner = new Pal("p2" + 1);
        Shared.One.Name = "one" + 1;
        Shared.One.Data = new int[] { 7, 8, 9 };
        Console.WriteLine(Shared.One.Partner.Label + " " + Shared.One.Name + " " + Shared.One.Data.Length);
        Shared.One.Partner = null;
        Shared.One.Partner = Shared.Pal;
        Shared.All[1].Partner = Shared.Pal;
        Console.WriteLine(Shared.One.Partner.Label + " " + Shared.All[1].Partner.Label);
        Shared.All[1].Partner = null;
        // arrays of immortals copied, cleared, replaced
        var copy = new Item[3];
        Array.Copy(Shared.All, copy, 3);
        Array.Clear(Shared.All, 0, 3);
        Console.WriteLine((Shared.All[0] == null) + " " + copy[0].Name + copy[1].Name + copy[2].Name);
        Array.Copy(copy, Shared.All, 3);
        Shared.All[0] = Make(5);
        Console.WriteLine(Shared.All[0].Name + " " + Shared.All[1].Name);
        // a static replaced: the old object is not freed under us
        var old = Replaced.Slot;
        Replaced.Slot = Make(9);
        Console.WriteLine(old.Name + " " + Replaced.Slot.Name);
        old = null;
        // weak references and the lock
        var weak = new WeakReference(Shared.One);
        GC.Collect();
        Console.WriteLine(weak.IsAlive + " " + ReferenceEquals(weak.Target, Shared.One));
        lock (Shared.Gate) { Console.WriteLine("locked " + (Shared.Gate.GetHashCode() == Shared.Gate.GetHashCode())); }
        // strings in the data: concatenated, compared, used as keys
        var d = new Dictionary<string, int>();
        foreach (var w in Shared.Words) d[w] = w.Length;
        Console.WriteLine(d["alpha"] + d["beta"] + " " + string.Join("+", Shared.Words) + " " + (Shared.Words[0] + "!"));
        Shared.Words[1] = Shared.Words[0] + "2";
        Console.WriteLine(Shared.Words[1]);
    }
}
