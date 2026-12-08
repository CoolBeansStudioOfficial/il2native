// live: 0
// SHIFT-5.md 2.9 C2: a ConditionalWeakTable<object, object> whose values come from its insertion sites. Its values (Note) point
// back at their keys (Doc): a cycle through the dependent handle that .NET collects with the key. Beside it, an unrelated cycle
// (Ring) whose nodes are keys of a second table of the same instantiation, with values (Tag) that point back at them. One hub
// for the instantiation joined the two (Doc, Note, Ring and Tag in one group); per key type, from the insertion sites, Doc's
// hub holds Note and Ring's holds Tag. Every object is freed when let go.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

sealed class Doc : Tracked { public int Id; public Doc(int id) { Id = id; } }
sealed class Note : Tracked { public object Of; public string Text; public Note(object of, string t) { Of = of; Text = t; } }
sealed class Ring : Tracked { public Ring Next; public int V; }
sealed class Tag : Tracked { public Ring Of; public Tag(Ring of) { Of = of; } }

static class P
{
    static readonly ConditionalWeakTable<object, object> s_notes = new();
    static readonly ConditionalWeakTable<object, object> s_tags = new();

    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    static int Docs(int n)
    {
        var docs = new List<Doc>();
        for (int i = 0; i < 8; i++)
        {
            var d = new Doc(n * 10 + i);
            s_notes.Add(d, new Note(d, "note " + d.Id));
            docs.Add(d);
        }
        int sum = 0;
        foreach (var d in docs) if (s_notes.TryGetValue(d, out var v) && v is Note note && note.Of == d) sum += note.Text.Length;
        return sum;
    }

    static int Rings(int n)
    {
        Ring first = new Ring { V = n }, last = first;
        for (int i = 1; i < 6; i++) { var r = new Ring { V = n + i }; last.Next = r; last = r; }
        last.Next = first;
        int sum = 0;
        var x = first;
        do { s_tags.AddOrUpdate(x, new Tag(x)); x = x.Next; } while (x != first);
        do { sum += x.V + (s_tags.TryGetValue(x, out var t) && ((Tag)t).Of == x ? 1 : 0); x = x.Next; } while (x != first);
        return sum;
    }

    static void Main()
    {
        for (int p = 0; p < 3; p++)
        {
            int a = Docs(p), b = Rings(p);
            Collect();
            Console.WriteLine($"phase {p}: {a} {b}, live {Tracked.Live}");
        }
        Collect();
        Console.WriteLine("live " + Tracked.Live);
    }
}
