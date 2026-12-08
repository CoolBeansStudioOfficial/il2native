// Shift 2 piece 2 (SHIFT-2.md 2.2): a borrow of `a.Tag` across a store to the same field of another object holds once the
// path alias test separates the two containers; across a store to the same field of the same object, reached through an
// alias (a parameter, an element, a value loaded twice), it flips: the store frees the old object, and the borrow, had it
// held, would read freed memory (the `new Box` after the store reuses it). Each borrowed value is printed after the store
// and after allocations of its size. IL2NATIVE_PATH_ALIAS_BREAK=1 clears every write the test is asked about: this program
// then prints reused memory (and the checked build traps).
using System;
using System.Runtime.CompilerServices;

sealed class Box { public long V; public Box(long v) { V = v; } }
sealed class Holder { public Box Tag; public Holder Other; public Holder(long v) { Tag = new Box(v); } }

static class Program
{
    static Box[] s_keep = new Box[64];
    static void Churn(int k) { for (int i = 0; i < s_keep.Length; i++) s_keep[i] = new Box(1000 + k * 100 + i); }

    // another object's field: the borrowed object stays where it is
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Other(Holder a, Holder b)
    {
        var t = a.Tag;
        b.Tag = new Box(-1);
        var junk = new Box(-2);
        return t.V * 10 + junk.V;
    }

    // the same object through a second parameter
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Alias(Holder a, Holder b)
    {
        var t = a.Tag;
        b.Tag = new Box(-3);
        var j1 = new Box(-4); var j2 = new Box(-5);
        return t.V * 10 + j1.V + j2.V;
    }

    // the same object loaded twice through a field
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Twice(Holder h)
    {
        var t = h.Other.Tag;
        var o = h.Other;
        o.Tag = new Box(-6);
        Churn(1);
        return t.V;
    }

    // the same object through an array element
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Elem(Holder a, Holder[] all, int i)
    {
        var t = a.Tag;
        all[i].Tag = new Box(-7);
        Churn(2);
        return t.V;
    }

    // a store of a different field of the same object: no conflict either way
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long OtherField(Holder a)
    {
        var t = a.Tag;
        a.Other = new Holder(-8);
        Churn(3);
        return t.V + a.Other.Tag.V;
    }

    static int Main()
    {
        var a = new Holder(7); var b = new Holder(8);
        Console.WriteLine("other " + Other(a, b) + " " + a.Tag.V + " " + b.Tag.V);
        Console.WriteLine("alias " + Alias(a, a) + " " + a.Tag.V);
        var h = new Holder(1) { Other = new Holder(11) };
        Console.WriteLine("twice " + Twice(h) + " " + h.Other.Tag.V);
        var all = new[] { new Holder(20), new Holder(21), new Holder(22) };
        Console.WriteLine("elem " + Elem(all[1], all, 1) + " " + Elem(all[0], all, 2) + " " + all[1].Tag.V + " " + all[2].Tag.V);
        Console.WriteLine("field " + OtherField(new Holder(30)));
        Console.WriteLine("keep " + s_keep[63].V);
        return 0;
    }
}
