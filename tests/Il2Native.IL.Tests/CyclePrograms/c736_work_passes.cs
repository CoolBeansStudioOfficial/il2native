// live: 1
// The work pattern (c730) with passes behind an interface and a generic worklist used by both sides: the type system's loader walks
// its types with a Worklist<TypeRec>, the work side's passes walk nodes with a Worklist<Node>, and each pass keeps per-phase state
// that refers to the nodes it saw. The same generic code holds a different side's objects per instantiation.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Worklist<T> where T : class
{
    readonly List<T> _items = new(); readonly HashSet<T> _seen = new();
    public bool Add(T x) { if (!_seen.Add(x)) return false; _items.Add(x); return true; }
    public T Take() { var x = _items[^1]; _items.RemoveAt(_items.Count - 1); return x; }
    public int Count => _items.Count;
}

class Context { public TypeRec Root; public int Loaded; public List<IPass> Passes = new(); }
class TypeRec { public TypeRec[] Refs = new TypeRec[2]; public string Name; }

interface IPass { void Run(Node n, Context c); int Result { get; } }
class Node : Tracked { public Node[] Succ = new Node[2]; public TypeRec Type; public int Id; }
class CountPass : Tracked, IPass { public int Result { get; private set; } public void Run(Node n, Context c) => Result++; }
class MarkPass : Tracked, IPass
{
    readonly List<Node> _marked = new(); public Node Last;
    public int Result => _marked.Count;
    public void Run(Node n, Context c) { if (n.Id % 2 == 0) _marked.Add(n); Last = n; }
}

static class P
{
    static Context s_ctx;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Context Open()
    {
        var c = new Context();
        var types = new TypeRec[6];
        for (int i = 0; i < types.Length; i++) types[i] = new TypeRec { Name = "T" + i };
        for (int i = 0; i < types.Length; i++) { types[i].Refs[0] = types[(i + 1) % types.Length]; types[i].Refs[1] = types[(i * 2) % types.Length]; }
        c.Root = types[0];
        var w = new Worklist<TypeRec>();
        w.Add(c.Root);
        while (w.Count > 0) { var t = w.Take(); c.Loaded++; foreach (var r in t.Refs) w.Add(r); }
        return c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Phase(Context c, int phase)
    {
        var passes = new List<IPass> { new CountPass(), new MarkPass() };
        var nodes = new Node[5 + phase];
        for (int i = 0; i < nodes.Length; i++) nodes[i] = new Node { Id = i, Type = c.Root.Refs[i % 2] };
        for (int i = 0; i < nodes.Length; i++) { nodes[i].Succ[0] = nodes[(i + 1) % nodes.Length]; nodes[i].Succ[1] = nodes[(i + 3) % nodes.Length]; }
        var w = new Worklist<Node>();
        w.Add(nodes[0]);
        while (w.Count > 0) { var n = w.Take(); foreach (var p in passes) p.Run(n, c); foreach (var s in n.Succ) w.Add(s); }
        int r = 0; foreach (var p in passes) r = r * 100 + p.Result;
        return r;
    }

    static int Settle()
    {
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        return Tracked.Live;
    }

    static void Main()
    {
        s_ctx = Open();
        for (int phase = 0; phase < 4; phase++)
            Console.WriteLine($"phase {phase}: passes {Phase(s_ctx, phase)}, work objects live after it: {Settle()}");
        Console.WriteLine(s_ctx.Loaded + " " + s_ctx.Passes.Count);
        s_ctx.Root = null;
        Console.WriteLine("at the end: " + Settle());
    }
}
