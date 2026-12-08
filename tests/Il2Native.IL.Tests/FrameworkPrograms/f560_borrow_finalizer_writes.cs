// Shift 2 piece 2 (SHIFT-2.md 2.2): a release can run a finalizer, and a finalizer's writes have root Any: a borrow of
// `s_holder.Tag` across the release of an object whose finalizer may overwrite `s_holder.Tag` keeps its own count, whatever
// the path test says. When the finalizer runs is the one allowed difference from .NET (SPEC 4.4), so nothing printed
// depends on whether it ran: the borrowed value is read into the output before the finalizer's value could be printed, and
// the holder's field is printed only as "set" or not after GC.Collect and WaitForPendingFinalizers.
using System;
using System.Runtime.CompilerServices;

sealed class Box { public long V; public Box(long v) { V = v; } }
sealed class Holder { public Box Tag = new Box(5); }
sealed class Writer
{
    public static Holder Target;
    ~Writer() { if (Target != null) Target.Tag = new Box(-1); }
}

static class Program
{
    static Holder s_holder = new();
    static Box[] s_keep = new Box[32];

    [MethodImpl(MethodImplOptions.NoInlining)] static Writer Make() => new Writer();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Across()
    {
        var t = s_holder.Tag;
        var w = Make();
        GC.KeepAlive(w);
        w = null;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        for (int i = 0; i < s_keep.Length; i++) s_keep[i] = new Box(100 + i);
        return t.V;
    }

    static int Main()
    {
        Writer.Target = s_holder;
        Console.WriteLine("borrowed " + Across());
        Console.WriteLine("tag " + (s_holder.Tag.V == 5 || s_holder.Tag.V == -1 ? "ok" : "bad"));
        Console.WriteLine("keep " + s_keep[31].V);
        return 0;
    }
}
