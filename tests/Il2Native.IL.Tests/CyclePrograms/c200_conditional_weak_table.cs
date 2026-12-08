// A ConditionalWeakTable's entries as key-to-value edges: a value that holds its own key does
// not keep the key alive, and a value that holds another key keeps only that key (the .NET page's example: A's value
// V1, B's value P2, P2 refers to A). Finalizers, weak references and the table's lookups must say what .NET's do once
// a collection has run.
// IL2NATIVE_DEPENDENT_PAIRS_BREAK=1, IL2NATIVE_CWT_SITES_BREAK=1 (no key type leads to
// its dependent hub) leave the cycle through the value never collected.
using System;
using System.Runtime.CompilerServices;

class Key
{
    public static int Dead;
    public readonly string Name;
    public Key(string n) { Name = n; }
    ~Key() { Dead++; }
}

class Val
{
    public static int Dead;
    public Key? Back;
    public string Tag = "";
    ~Val() { Dead++; }
}

// (a group with finalizers: the short weak references to all its members are cleared before any finalizer runs)
class Fin
{
    public static int Ran, SawCleared;
    public Fin? Peer;
    public WeakReference? W;
    ~Fin() { Ran++; if (W == null || W.Target == null) SawCleared++; }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void FinPair()
    {
        var a = new Fin(); var b = new Fin();
        a.Peer = b; b.Peer = a;
        a.W = new WeakReference(b); b.W = new WeakReference(a);
    }

    static readonly ConditionalWeakTable<Key, Val> s_table = new();
    static Key? s_keep;

    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference SelfHeld()
    {
        var k = new Key("self");
        s_table.Add(k, new Val { Back = k, Tag = "holds its key" });
        return new WeakReference(k);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (WeakReference b, WeakReference p2) Chain()
    {
        var a = new Key("A"); var b = new Key("B");
        s_table.Add(a, new Val { Tag = "V1" });
        var p2 = new Val { Back = a, Tag = "P2" };
        s_table.Add(b, p2);
        s_keep = a;
        return (new WeakReference(b), new WeakReference(p2));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Lookup(Key k) => s_table.TryGetValue(k, out var v) ? v.Tag + (v.Back == null ? "" : " -> " + v.Back.Name) : "none";

    [MethodImpl(MethodImplOptions.NoInlining)]
    static WeakReference Replaced()
    {
        // a key whose value is replaced by one that holds it: the old value goes, the key with the new one later
        var k = new Key("R");
        s_table.Add(k, new Val { Tag = "first" });
        s_table.AddOrUpdate(k, new Val { Back = k, Tag = "second" });
        return new WeakReference(k);
    }

    static void Main()
    {
        var w = SelfHeld();
        Collect();
        Console.WriteLine($"self-held: alive {w.IsAlive}, keys dead {Key.Dead}, values dead {Val.Dead}");

        var (wb, wp2) = Chain();
        Collect();
        Console.WriteLine($"chain: B alive {wb.IsAlive}, P2 alive {wp2.IsAlive}, A's value {Lookup(s_keep!)}, keys dead {Key.Dead}, values dead {Val.Dead}");
        s_keep = null;
        Collect();
        Console.WriteLine($"A let go: keys dead {Key.Dead}, values dead {Val.Dead}");

        var wr = Replaced();
        Collect();
        Console.WriteLine($"replaced: alive {wr.IsAlive}, keys dead {Key.Dead}, values dead {Val.Dead}");

        FinPair();
        Collect();
        Console.WriteLine($"finalizers {Fin.Ran}, each saw its peer's weak reference cleared: {Fin.SawCleared == Fin.Ran}");
    }
}
