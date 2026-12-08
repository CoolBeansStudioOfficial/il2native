// Strict borrows (Memory/Borrows.cs): a reference read out of a field of a struct that a ref argument names is borrowed
// only where nothing runs between the load and its last use (no call, no store, no release). Here the read is used after
// a call that replaces the field through the same ref; then an object of the same size is made, and the old item read.
// IL2NATIVE_NO_STRICT_BORROWS=1: the same output.
// IL2NATIVE_STRICT_BORROWS_BREAK=1 (calls let run inside the borrow) reads the freed item.
using System;
using System.Runtime.CompilerServices;

sealed class Item { public string Tag; public long V; public Item(int v) { V = v; Tag = "item" + v; } }
sealed class Junk { public string S = ""; public long V; }
struct Slot { public Item I; public int N; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Replace(ref Slot s, int v) { for (int i = 0; i < 1; i++) s.I = new Item(v); s.N++; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Junk MakeJunk(int v) { var j = new Junk(); for (int i = 0; i < 1; i++) j.V = -v; return j; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Read(ref Slot s, int v)
    {
        var x = s.I;
        Replace(ref s, v);
        var j = MakeJunk(v);
        string r = x.Tag + " -> " + s.I.Tag;
        return r + " " + j.V;
    }

    static int Main(string[] args)
    {
        var s = new Slot { I = new Item(1 + args.Length) };
        for (int v = 2; v < 5; v++) Console.WriteLine(Read(ref s, v));
        Console.WriteLine(s.N);
        return 0;
    }
}
