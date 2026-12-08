// Shift 2's uniqueness: an item stored into one list's array through CollectionsMarshal.AsSpan (a store through a span's
// element address) and added to a second list is in two arrays: the elements' key is Shared, and a write through one
// list's item shows through the other's.
// owners: shared Item[]
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

sealed class Item { public string Name; public int N; public Item(string n, int v) { Name = n; N = v; } }

static class Program
{
    static void Main()
    {
        var a = new List<Item>();
        var b = new List<Item>();
        for (int i = 0; i < 4; i++) a.Add(new Item("a" + i, i));
        var span = CollectionsMarshal.AsSpan(a);
        for (int i = 0; i < span.Length; i += 2)
        {
            var x = new Item("x" + i, 10 * i);
            span[i] = x;
            b.Add(x);
        }
        b[1].N += 5;
        b[0].Name = "first";
        foreach (var it in a) Console.Write(it.Name + "=" + it.N + " ");
        Console.WriteLine();
        Console.WriteLine(b.Count + " " + (ReferenceEquals(a[2], b[1]) ? "same" : "different"));
    }
}
