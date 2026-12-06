// live: 0
// SHIFT-5.md 2.9 C2: an insertion through a delegate made at run time (Delegate.CreateDelegate over a method found by name):
// the analysis does not see which method the factory runs, so the table's values stay object's cone. The value (Back) points
// at its key through an object field, a cycle the hub must see; and a value of another type (Holder) goes in by AddOrUpdate.
// Every object is freed when let go.
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

sealed class Item : Tracked { public int Id; public Item(int id) { Id = id; } }
sealed class Back : Tracked { public object Of; public Back(object of) { Of = of; } }
sealed class Holder : Tracked { public object Of; }

static class P
{
    static readonly ConditionalWeakTable<object, object> s_table = new();

    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    public static object MakeBack(object k) => new Back(k);

    static int Run(int n, ConditionalWeakTable<object, object>.CreateValueCallback make)
    {
        var items = new List<Item>();
        for (int i = 0; i < 6; i++) items.Add(new Item(n * 10 + i));
        int sum = 0;
        foreach (var it in items)
        {
            var v = s_table.GetValue(it, make);
            sum += v is Back b && b.Of == it ? it.Id : -1000;
        }
        var extra = new Item(99);
        s_table.AddOrUpdate(extra, new Holder { Of = extra });
        sum += s_table.TryGetValue(extra, out var h) && ((Holder)h).Of == extra ? 1 : 0;
        return sum;
    }

    static void Main()
    {
        var mi = typeof(P).GetMethod("Make" + "Back", BindingFlags.Public | BindingFlags.Static);
        var make = (ConditionalWeakTable<object, object>.CreateValueCallback)Delegate.CreateDelegate(typeof(ConditionalWeakTable<object, object>.CreateValueCallback), mi);
        for (int p = 0; p < 3; p++)
        {
            int s = Run(p, make);
            Collect();
            Console.WriteLine($"phase {p}: {s}, live {Tracked.Live}");
        }
        Collect();
        Console.WriteLine("live " + Tracked.Live);
    }
}
