// live: 0
// SHIFT-5.md 2.9 C2: a table's values from its insertion sites, where the only site is a factory (GetValue's callback and
// GetOrCreateValue's Activator): the values are what the factory's call in the table returns. Cache is made only by the
// callback and points back at its key (a cycle through the dependent handle); Slot only by GetOrCreateValue, filled with a
// back reference after. A type the factory gives that the hub missed would keep its key: here every object is freed.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

sealed class Key : Tracked { public int Id; public Key(int id) { Id = id; } }
sealed class Cache : Tracked { public Key Of; public int Hits; public Cache(Key k) { Of = k; } }
sealed class Slot : Tracked { public Key Of; public int N; }

static class P
{
    static readonly ConditionalWeakTable<Key, Cache> s_cache = new();
    static readonly ConditionalWeakTable<Key, Slot> s_slots = new();

    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    static Cache Make(Key k) => new Cache(k);

    static int Run(int n)
    {
        var keys = new List<Key>();
        for (int i = 0; i < 10; i++) keys.Add(new Key(n * 10 + i));
        int sum = 0;
        for (int r = 0; r < 2; r++)
            foreach (var k in keys)
            {
                var c = s_cache.GetValue(k, Make);
                c.Hits++;
                var s = s_slots.GetOrCreateValue(k);
                s.Of = k;
                s.N += k.Id;
                sum += c.Hits + (c.Of == k ? 1 : 0) + s.N;
            }
        return sum;
    }

    static void Main()
    {
        for (int p = 0; p < 3; p++)
        {
            int s = Run(p);
            Collect();
            Console.WriteLine($"phase {p}: {s}, live {Tracked.Live}");
        }
        Collect();
        Console.WriteLine("live " + Tracked.Live);
    }
}
