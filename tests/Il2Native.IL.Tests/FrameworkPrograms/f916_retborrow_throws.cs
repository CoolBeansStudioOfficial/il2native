// Borrowed returns through methods that check and throw (Memory/Signatures.cs ReturnPath; MEMORY-IR 4.4): a getter
// whose only call is a throw helper (List<T>'s indexer, ThrowHelper.ThrowArgumentOutOfRange...) returns its path as a
// borrow; the caller's proofs keep the value alive when the list's slot is written or the list cleared while it is used.
// IL2NATIVE_NO_RETBORROW_THROWS=1: such getters return owned, as before.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Node { public int V; public string Name = ""; public Node? Next; }

sealed class Bag
{
    readonly Node[] _items = new Node[4];
    public int Count;
    [MethodImpl(MethodImplOptions.NoInlining)] static void Fail(int i) => throw new ArgumentOutOfRangeException(nameof(i), "bad index " + i);
    public Node Get(int i) { if ((uint)i >= (uint)Count) Fail(i); return _items[i]; }
    public Node GetOrThrow(int i) { if (i < 0) throw new InvalidOperationException("negative " + i); return _items[i]; }
    public void Set(int i, Node n) { _items[i] = n; if (i >= Count) Count = i + 1; }
}

static class Program
{
    static List<Node> s_list = new();

    [MethodImpl(MethodImplOptions.NoInlining)] static Node Make(int v) => new Node { V = v, Name = "n" + v };

    static int Main()
    {
        var list = new List<Node> { Make(1), Make(2), Make(3) };
        // read, then the slot written while the value is still used
        var a = list[0];
        list[0] = Make(10);
        Console.WriteLine($"a {a.V} {a.Name} list0 {list[0].V}");
        // read, then the list cleared
        var b = list[1];
        list.Clear();
        Console.WriteLine($"b {b.V} {b.Name} count {list.Count}");
        // out of range
        try { Console.WriteLine(list[5].V); } catch (ArgumentOutOfRangeException e) { Console.WriteLine("caught " + e.GetType().Name); }
        // a static list read in a loop, its slots rewritten (the frames' churn shape)
        for (int i = 0; i < 50; i++) s_list.Add(Make(i));
        long sum = 0;
        int w = 0;
        for (int i = 0; i < s_list.Count; i++)
        {
            var p = s_list[i];
            p.V -= 1;
            if (p.V % 3 != 0) { s_list[w++] = p; sum += p.Name.Length; }
        }
        s_list.RemoveRange(w, s_list.Count - w);
        Console.WriteLine($"churn {sum} {s_list.Count} {s_list[0].Name} {s_list[s_list.Count - 1].V}");
        // a getter of its own with a throw helper and with a throw
        var bag = new Bag();
        bag.Set(0, Make(5)); bag.Set(1, Make(6));
        var c = bag.Get(1);
        bag.Set(1, Make(7));
        Console.WriteLine($"c {c.V} {c.Name} now {bag.Get(1).V}");
        try { bag.Get(3); } catch (ArgumentOutOfRangeException e) { Console.WriteLine("bag " + e.Message.Split('\n')[0].Split(" (")[0]); }
        var d = bag.GetOrThrow(0);
        bag.Set(0, Make(8));
        Console.WriteLine($"d {d.V} {d.Name}");
        try { bag.GetOrThrow(-2); } catch (InvalidOperationException e) { Console.WriteLine(e.Message); }
        // a chain read through borrowed results
        var head = Make(100);
        head.Next = Make(101);
        var holder = new List<Node> { head };
        var n2 = holder[0].Next!;
        holder[0].Next = null;
        holder[0] = Make(0);
        Console.WriteLine($"n2 {n2.V} {n2.Name}");
        return 0;
    }
}
