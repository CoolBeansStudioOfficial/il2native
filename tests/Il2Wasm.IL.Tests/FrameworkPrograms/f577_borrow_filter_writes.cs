// Shift 2 piece 2 (SHIFT-2.md 2.2, MEMORY-IR 7.2): an exception filter runs in the first pass, before the handler of any
// frame below it. A borrow of `h.Tag` live into a handler must keep its count when a filter up the stack overwrites
// `h.Tag`: the filter's writes (FilterMods) are not a call's of this body and have no path the alias test could compare.
using System;
using System.Runtime.CompilerServices;

sealed class Box { public long V; public Box(long v) { V = v; } }
sealed class Holder { public Box Tag; public Holder(long v) { Tag = new Box(v); } }

static class Program
{
    static Holder s_h = new(3);
    static Box[] s_keep = new Box[32];

    static bool Overwrite()
    {
        s_h.Tag = new Box(-9);
        for (int i = 0; i < s_keep.Length; i++) s_keep[i] = new Box(200 + i);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)] static void Throw(int k) { if (k > 0) throw new InvalidOperationException("k" + k); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Inner(Holder h, int k)
    {
        var t = h.Tag;
        try { Throw(k); return t.V; }
        catch (ArgumentException) { return -1; }
        finally { Console.WriteLine("finally " + t.V); }
    }

    static int Main()
    {
        try { Console.WriteLine("inner " + Inner(s_h, 1)); }
        catch (InvalidOperationException e) when (Overwrite()) { Console.WriteLine("caught " + e.Message + " " + s_h.Tag.V); }
        Console.WriteLine("normal " + Inner(s_h, 0));
        return 0;
    }
}
