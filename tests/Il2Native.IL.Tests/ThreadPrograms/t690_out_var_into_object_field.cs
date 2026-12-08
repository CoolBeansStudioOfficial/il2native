// A reference that comes out of an `out var` (a deconstruction's out parameter, and a plain method's), stored into a
// struct's object field in a List that a worker fills and the main thread reads. The out local is address-taken, and
// its read must have a type set (TypeSets' per-local keys, IL2NATIVE_LOCAL_KEYS): before them it was unknown, the
// field held every type, and the thread analysis took every constructed type as shared ("saturated by ..."; every
// count atomic, every group locked). The stored types are shared; a type the main thread alone uses stays local.
// The `ref` shapes beside it: a local stored before its address is passed, read through the address by the callee; a
// parameter whose address is passed; a local written through its address by a callee, then read. The main thread's
// own `out var` objects, stored into another struct's object field in a List no worker sees, stay local too.
// escape: shared Item, Other, Entry
// escape: local Private, PrivateNode, Lone
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

class Item { public int V; public Item(int v) { V = v; } public override string ToString() => "Item" + V; }
class Other { public string S; public Other(string s) { S = s; } public override string ToString() => "Other:" + S; }
class Entry { public string Name = ""; public override string ToString() => "Entry " + Name; }

struct Ins { public int Op; public object? Ref; }

sealed class Pair
{
    readonly object _a; readonly int _b;
    public Pair(object a, int b) { _a = a; _b = b; }
    public void Deconstruct(out object a, out int b) { a = _a; b = _b; }
    [MethodImpl(MethodImplOptions.NoInlining)] public void Get(out object a, out int b) { a = _a; b = _b; }
}

class PrivateNode { public PrivateNode? Next; public int V; }
class Lone { public int V; public Lone(int v) { V = v; } public override string ToString() => "Lone" + V; }
struct Mine { public int Op; public object? Ref; }
class Private
{
    public PrivateNode? Head;
    public int Sum() { int s = 0; for (var n = Head; n != null; n = n.Next) s += n.V; return s; }
}

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)] static string ReadThrough(ref object o) => o.ToString()!;
    [MethodImpl(MethodImplOptions.NoInlining)] static void WriteThrough(ref object o, int i) { o = i % 2 == 0 ? new Item(100 + i) : new Other("w" + i); }
    [MethodImpl(MethodImplOptions.NoInlining)] static string ParamAddress(object p) => ReadThrough(ref p);
    [MethodImpl(MethodImplOptions.NoInlining)] static bool TryLone(int i, out object o) { o = new Lone(i); return i % 3 != 0; }

    static void Fill(List<Ins> o, Dictionary<object, int> local, Pair[] pairs)
    {
        // (StaticLoads.Run's shape: a foreach deconstruction over a dictionary, the out local stored into the field)
        foreach (var (slot, h) in local) o.Add(new Ins { Op = h, Ref = slot });
        foreach (var p in pairs) { p.Get(out var slot, out var h); o.Add(new Ins { Op = h, Ref = slot }); }
        foreach (var p in pairs) { var (a, b) = p; o.Add(new Ins { Op = b + 10, Ref = a }); }
        for (int i = 0; i < 4; i++)
        {
            object x = new Entry { Name = "e" + i };
            string seen = ReadThrough(ref x);
            WriteThrough(ref x, i);
            o.Add(new Ins { Op = 20 + i, Ref = x });
            o.Add(new Ins { Op = 30 + i, Ref = seen + "/" + ParamAddress(x) });
        }
    }

    static void Main()
    {
        var local = new Dictionary<object, int>(ReferenceEqualityComparer.Instance) { [new Item(1)] = 1, [new Other("a")] = 2 };
        var pairs = new[] { new Pair(new Item(3), 3), new Pair(new Other("b"), 4), new Pair(new Entry { Name = "p" }, 5) };
        var list = new List<Ins>();
        var t = new Thread(() => Fill(list, local, pairs));
        t.Start();
        // (the main thread's own objects, never handed to the worker or stored where it reads)
        var priv = new Private();
        for (int i = 1; i <= 5; i++) priv.Head = new PrivateNode { V = i, Next = priv.Head };
        var mine = new List<Mine>();
        for (int i = 0; i < 4; i++) if (TryLone(i, out var lone)) mine.Add(new Mine { Op = i, Ref = lone });
        t.Join();
        foreach (var ins in list) Console.WriteLine(ins.Op + " " + ins.Ref + " " + (ins.Ref?.GetType().Name ?? "null"));
        Console.WriteLine("private " + priv.Sum());
        foreach (var m in mine) Console.WriteLine("mine " + m.Op + " " + m.Ref);
    }
}
