// live: 2
// Reflection sets a static of one class (Registry.Current) and a field written through __makeref of another (Slot.Value):
// the static's old values are released as they are replaced, the field written by address keeps .NET's values, and the
// other class's static readonly cache keeps its object to the end (two objects left: the cache and the registry's last).
using System;
using System.Reflection;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Item : Tracked { public Item Self; public int N; }
class Registry { public static Item Current; }
class Cache { public static readonly Item Kept = new Item { N = -1 }; }
class Slot { public Item Value; }

static class P
{
    static void Main()
    {
        var cur = typeof(Registry).GetField("Current", BindingFlags.Public | BindingFlags.Static)!;
        var slot = new Slot();
        for (int i = 0; i < 8; i++)
        {
            var it = new Item { N = i }; it.Self = it;
            cur.SetValue(null, it);
            TypedReference tr = __makeref(slot.Value);
            __refvalue(tr, Item) = new Item { N = 100 + i };
        }
        slot.Value = null;
        Console.WriteLine(Registry.Current.N + " " + ((Item)cur.GetValue(null)!).Self.N + " " + Cache.Kept.N);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
    }
}
