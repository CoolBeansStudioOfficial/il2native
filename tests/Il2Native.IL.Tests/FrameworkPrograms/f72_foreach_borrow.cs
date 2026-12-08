// foreach over a List's (or Dictionary's) struct enumerator: its `finally { Dispose(); }` of an empty Dispose is dropped
// at import (Ir/Importer.cs EmptyFinally), so the loop's locals are SSA values, and the element read out of the
// enumerator's _current is a borrow of the enumerator variable (Memory/Borrows.cs, a field of a struct variable whose
// address only its own methods get). The element stays alive while the loop body empties the list; a Dispose that does
// something still runs on every way out; an exception, a break, a return and a list changed under the loop behave as in
// .NET. IL2NATIVE_NO_EMPTY_FINALLY=1 and IL2NATIVE_NO_STRUCT_FIELD_BORROWS=1: as before.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Node
{
    public string Name; public Node Next; public List<Node> Kids = new(); public int Id;
    public static int Live;
    public Node(string n, int id) { Name = n; Id = id; Live++; }
    ~Node() { Live--; }
}

struct Counting : IDisposable
{
    public static int Disposed;
    public int N;
    public bool MoveNext() => ++N < 4;
    public int Current => N;
    public void Dispose() { Disposed++; }
}
struct CountingBox { public Counting E; public Counting GetEnumerator() => E; }

static class Program
{
    static string Try(Func<string> f)
    {
        try { return f(); }
        catch (InvalidOperationException) { return "InvalidOperation"; }
        catch (Exception e) { return e.GetType().Name; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Sum(List<Node> l) { long s = 0; foreach (var n in l) s += n.Id + n.Name.Length; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Clearing(List<Node> l) { long s = 0; foreach (var n in l) { l.Clear(); s += n.Name.Length + n.Id; } return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Replacing(List<Node> l)
    {
        var sb = new System.Text.StringBuilder();
        try { foreach (var n in l) { l[0] = new Node("fresh", 9); sb.Append(n.Name).Append(','); } }
        catch (InvalidOperationException) { sb.Append("modified"); }
        return sb.ToString();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Breaking(List<Node> l) { long s = 0; foreach (var n in l) { if (n.Id == 2) break; s += n.Id; } return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Returning(List<Node> l) { foreach (var n in l) if (n.Id == 3) return n.Id * 100; return -1; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Throwing(List<Node> l) { long s = 0; try { foreach (var n in l) { s += n.Id; if (n.Id == 2) throw new ArgumentException("x"); } } catch (ArgumentException) { s += 1000; } return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Nested(List<Node> l) { long s = 0; foreach (var a in l) foreach (var b in l) s += a.Id * b.Id; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Recursive(Node n) { long s = n.Id; foreach (var k in n.Kids) s += Recursive(k); return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Dict(Dictionary<int, Node> d) { long s = 0; foreach (var kv in d) s += kv.Key + kv.Value.Name.Length; foreach (var v in d.Values) s += v.Id; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Custom() { long s = 0; var b = new CountingBox(); foreach (var x in b) s += x; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long CustomBreak() { var b = new CountingBox(); foreach (var x in b) { if (x == 2) return x; } return -1; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Keeps(List<Node> l) { var kept = new List<Node>(); foreach (var n in l) kept.Add(n); l.Clear(); GC.Collect(); GC.WaitForPendingFinalizers(); long s = 0; foreach (var n in kept) s += n.Id; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ArrayAndString(Node[] a, string t) { long s = 0; foreach (var n in a) s += n.Id; foreach (var c in t) s += c; return s; }

    static List<Node> Make(int n) { var l = new List<Node>(); for (int i = 1; i <= n; i++) l.Add(new Node("n" + i, i)); return l; }

    static int Main()
    {
        Console.WriteLine("sum " + Sum(Make(5)) + " " + Sum(new List<Node>()));
        Console.WriteLine("clearing " + Try(() => Clearing(Make(1)).ToString()) + " " + Try(() => Clearing(Make(3)).ToString()));
        Console.WriteLine("replacing " + Replacing(Make(3)));
        Console.WriteLine("breaking " + Breaking(Make(5)) + " returning " + Returning(Make(5)) + " " + Returning(Make(2)));
        Console.WriteLine("throwing " + Throwing(Make(5)) + " " + Throwing(Make(1)));
        Console.WriteLine("nested " + Nested(Make(6)));
        var root = new Node("r", 1);
        for (int i = 0; i < 3; i++) { var k = new Node("k" + i, 10 + i); root.Kids.Add(k); for (int j = 0; j < 2; j++) k.Kids.Add(new Node("g", 100 + j)); }
        Console.WriteLine("recursive " + Recursive(root));
        var d = new Dictionary<int, Node>(); for (int i = 0; i < 6; i++) d[i * 7] = new Node("d" + i, i);
        Console.WriteLine("dict " + Dict(d));
        Counting.Disposed = 0;
        Console.WriteLine("custom " + Custom() + " " + CustomBreak() + " disposed " + Counting.Disposed);
        Console.WriteLine("keeps " + Keeps(Make(4)));
        Console.WriteLine("arrays " + ArrayAndString(Make(3).ToArray(), "abc"));
        return 0;
    }
}
