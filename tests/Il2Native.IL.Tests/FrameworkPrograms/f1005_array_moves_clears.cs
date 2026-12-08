// Array.Copy within one array and Array.Clear of references (Lower/Runtime2.cs, rt.array_copy and rt.array_clear): a move
// whose ranges overlap (List.RemoveAt, Insert, RemoveRange) counts only its ends, each object moved from slot to slot keeping
// its count; a clear nulls each slot before it lets the slot's object go, so a destruction that runs then (a finalizer
// reading the array, here run by a release in the same statement as .NET's collector would run it later) never finds its
// own object still in the array. Junk of the same size is made after each move, and every item read back.
// IL2NATIVE_NO_SAME_ARRAY_MOVE=1 and IL2NATIVE_NO_CLEAR_IN_ORDER=1: as before.
// IL2NATIVE_SAME_ARRAY_MOVE_BREAK=1 (the ends counted the other way round) frees items still in the list, and
// IL2NATIVE_CLEAR_IN_ORDER_BREAK=1 (every object let go before the zeros) lets the finalizer see the array's old slots.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Item { public int V; public string Tag; public Item(int v) { V = v; Tag = "i" + v; } }

sealed class Watched
{
    public static Watched?[]? Arr;
    public static int SeenNonNull;
    public int K;
    // (counts the times it finds itself still in the array: an object's own slot is null before it is let go)
    ~Watched() { if (Arr != null) foreach (var w in Arr) if (ReferenceEquals(w, this)) SeenNonNull++; }
}

static class Program
{
    static readonly List<Item> s_junk = new();
    [MethodImpl(MethodImplOptions.NoInlining)] static void Junk(int k) { for (int i = 0; i < 4; i++) s_junk.Add(new Item(-k * 10 - i)); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Moves()
    {
        var list = new List<Item>();
        for (int i = 0; i < 10; i++) list.Add(new Item(i));
        list.RemoveAt(0); Junk(1);
        list.RemoveAt(3); Junk(2);
        list.RemoveRange(1, 2); Junk(3);
        list.Insert(1, new Item(100)); Junk(4);
        list.Insert(0, new Item(200)); Junk(5);
        var parts = new List<string>();
        foreach (var it in list) parts.Add(it.Tag + ":" + it.V);
        return string.Join(",", parts);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Clear()
    {
        var arr = new Watched?[4];
        Watched.Arr = arr;
        for (int i = 0; i < arr.Length; i++) arr[i] = new Watched { K = i };
        Array.Clear(arr);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Watched.Arr = null;
        return Watched.SeenNonNull;
    }

    static int Main()
    {
        Console.WriteLine("moves " + Moves());
        Console.WriteLine("clear saw " + Clear());
        s_junk.Clear();
        return 0;
    }
}
