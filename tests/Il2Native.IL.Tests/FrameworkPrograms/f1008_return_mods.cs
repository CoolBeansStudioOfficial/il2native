// A call's effects on a borrow (Memory/Borrows.cs CallEffect): where nothing the borrow keeps is live into a handler of the
// call's exception, only what the callee may write on the runs that return counts (a callee that always throws writes
// nothing then); where the borrowed value is used in the catch, everything the callee may write counts, its runs that
// throw too. Here the callee replaces the holder's item and then throws, and the catch reads the item read before the
// call (it must have kept its count). An object of the same size is made in between.
// IL2NATIVE_NO_RETURN_MODS=1: every call's full effects, the same output.
// IL2NATIVE_RETURN_MODS_BREAK=1 (only the normal return's effects, though the borrow is live into the handler) reads the
// freed item.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Item { public string Tag; public long V; public Item(int v) { V = v; Tag = "item" + v; } }
sealed class Junk { public string S; public long V; }
sealed class Holder { public Item Item = new Item(1); }
sealed class Stop : Exception { public Stop() : base("stop") { } }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ReplaceThenThrow(Holder h, int v) { h.Item = new Item(v); throw new Stop(); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Run(Holder h, int v)
    {
        var x = h.Item;
        try
        {
            ReplaceThenThrow(h, v);
        }
        catch (Stop)
        {
            var a = new Junk { V = -100 }; var b = new Junk { V = -101 }; var c = new Junk { V = -102 };
            return x.Tag + " " + x.V + " -> " + h.Item.Tag + " " + (a.V + b.V + c.V);
        }
        return "none";
    }

    static int Main()
    {
        var h = new Holder();
        for (int v = 2; v < 5; v++) Console.WriteLine(Run(h, v));
        return 0;
    }
}
