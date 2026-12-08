// A value read out of a field of an owned value (`p.Tag` of the element `p` the loop took out of a list) is a borrow that
// holds while the plan keeps `p` alive to its last use, although `p` itself is not used after the load: no count at the
// load, none at the end. What would end the borrow still does: the field written, the owner's count dropped through
// another path, a call that stores into the field. The strings live on while they are used, and the objects are freed
// when .NET frees them (the live counts are .NET's). IL2NATIVE_NO_ROOT_EXTEND=1: the load is counted, as before.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static readonly int[] Live = new int[8];
    readonly int _k;
    public Tracked(int k) { _k = k; Live[k]++; }
    ~Tracked() { Live[_k]--; }
}
sealed class Item : Tracked { public string Tag; public Item Next; public int N; public Item(int k, string t, int n) : base(k) { Tag = t; N = n; } }

static class Program
{
    static List<Item> s_items = new();
    static string s_log = "";

    [MethodImpl(MethodImplOptions.NoInlining)] static void Note(string s) { s_log += s + ";"; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Mutate() { s_items.Clear(); s_items.Add(new Item(0, "replaced", 99)); }

    // the element is not used after its field is read; the string is, after a call that empties the list
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long A()
    {
        long s = 0;
        for (int i = 0; i < s_items.Count; i++)
        {
            var p = s_items[i];
            var t = p.Tag;
            Mutate();
            s += t.Length;
            Note(t);
        }
        return s;
    }

    // the field is overwritten between the read and the use: the old string must still be what is used
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string B(Item p)
    {
        var t = p.Tag;
        p.Tag = "changed " + p.N;
        return t + "|" + p.Tag;
    }

    // the owner dies through another path while the string is in use
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string C()
    {
        var holder = new Item(1, "held-" + DateTime.Now.Year.ToString().Length, 1);
        var p = holder;
        var t = p.Tag;
        holder = null;
        p = null;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return t + t.Length;
    }

    // a chain: p.Next.Tag, both links read once, the string used after the list is rebuilt
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string D()
    {
        var a = new Item(2, "a", 1) { Next = new Item(2, "inner " + s_items.Count, 2) };
        var t = a.Next.Tag;
        a.Next = new Item(2, "other", 3);
        a = null;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return t;
    }

    // in a loop with a conditional release of the owner path
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long E(List<Item> items)
    {
        long s = 0;
        string last = null;
        foreach (var p in items)
        {
            var t = p.Tag;
            if (p.N % 2 == 0) items.Count.ToString();
            if (last != null) s += last.Length;
            last = t;
        }
        return s + last.Length;
    }

    // an exception between the read and the use
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string F(List<Item> items)
    {
        string t = null;
        try
        {
            var p = items[0];
            t = p.Tag;
            items.Clear();
            var q = items[0];
            return "no";
        }
        catch (ArgumentOutOfRangeException) { return "caught " + t; }
    }

    // (a type on no cycle of references: the rule applies only to such roots; Item above has a Next of its own type)
    sealed class Leafy { public string Tag; public int N; public Leafy(string t, int n) { Tag = t; N = n; } }
    static List<Leafy> s_leafy = new();
    [MethodImpl(MethodImplOptions.NoInlining)] static void MutateLeafy() { s_leafy.Clear(); s_leafy.Add(new Leafy("replaced", 99)); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long G()
    {
        long s = 0;
        for (int i = 0; i < s_leafy.Count; i++)
        {
            var p = s_leafy[i];
            var t = p.Tag;
            MutateLeafy();
            s += t.Length;
            Note(t);
        }
        var q = s_leafy[0];
        string u = q.Tag;
        s_leafy[0] = new Leafy("other", 1);
        return s + u.Length;
    }

    static int Main()
    {
        for (int i = 0; i < 4; i++) s_items.Add(new Item(0, "tag" + i, i));
        Console.WriteLine("A " + A() + " " + s_log + " " + s_items.Count);
        var it = new Item(3, "start", 5);
        Console.WriteLine("B " + B(it));
        Console.WriteLine("C " + C());
        Console.WriteLine("D " + D());
        var l = new List<Item>(); for (int i = 0; i < 6; i++) l.Add(new Item(4, "x" + new string('y', i), i));
        Console.WriteLine("E " + E(l));
        var l2 = new List<Item> { new Item(5, "first", 1), new Item(5, "second", 2) };
        Console.WriteLine("F " + F(l2));
        for (int i = 0; i < 3; i++) s_leafy.Add(new Leafy("leaf" + i, i));
        Console.WriteLine("G " + G() + " " + s_log + " " + s_leafy.Count);
        return 0;
    }
}
