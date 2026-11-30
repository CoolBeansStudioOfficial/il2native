// live: 0
// Moves within one array of references (List.Insert, RemoveAt, RemoveRange, InsertRange, Array.Copy over itself, overlapping
// both ways): each moved object keeps its count, the slots a move overwrites lose theirs and the ones it vacates keep the copy
// (Runtime2.EmitArrayFns "copy": only the ends count). A count wrong either way is a leak (live: 0) or a use of a freed object.
using System;
using System.Collections.Generic;

sealed class Item { public int Id; public string Name = ""; public Item(int id) { Id = id; Name = "n" + id; } }

static class Program
{
    static long Sum(List<Item> l) { long s = 0; for (int i = 0; i < l.Count; i++) s = s * 31 + l[i].Id + l[i].Name.Length; return s; }

    static void Main()
    {
        long total = 0;
        var list = new List<Item>();
        for (int i = 0; i < 40; i++) list.Add(new Item(i));
        total += Sum(list);
        list.RemoveAt(0); total += Sum(list);
        list.RemoveAt(10); total += Sum(list);
        list.RemoveAt(list.Count - 1); total += Sum(list);
        list.Insert(0, new Item(100)); total += Sum(list);
        list.Insert(5, new Item(101)); total += Sum(list);
        list.Insert(list.Count, new Item(102)); total += Sum(list);
        list.RemoveRange(3, 7); total += Sum(list);
        list.RemoveRange(0, 4); total += Sum(list);
        list.InsertRange(2, new[] { new Item(200), new Item(201), new Item(202) }); total += Sum(list);
        list.Reverse(); total += Sum(list);
        // Array.Copy over itself, to the left, to the right, a range longer than the shift, shorter, onto itself
        var arr = new Item[20];
        for (int i = 0; i < arr.Length; i++) arr[i] = new Item(300 + i);
        Array.Copy(arr, 5, arr, 2, 10);
        total += Sum(new List<Item>(arr));
        Array.Copy(arr, 2, arr, 6, 12);
        total += Sum(new List<Item>(arr));
        Array.Copy(arr, 0, arr, 3, 2);
        total += Sum(new List<Item>(arr));
        Array.Copy(arr, 7, arr, 7, 5);
        Array.Copy(arr, 10, arr, 1, 3);
        total += Sum(new List<Item>(arr));
        Array.Clear(arr, 0, arr.Length);
        // a queue-like use: remove from the front over and over
        var q = new List<Item>();
        for (int i = 0; i < 200; i++) { q.Add(new Item(i)); if (i % 3 == 0) q.RemoveAt(0); if (i % 50 == 0) q.RemoveRange(0, q.Count / 2); }
        total += Sum(q);
        Console.WriteLine(total + " " + list.Count + " " + q.Count);
        list.Clear(); q.Clear();
    }
}
