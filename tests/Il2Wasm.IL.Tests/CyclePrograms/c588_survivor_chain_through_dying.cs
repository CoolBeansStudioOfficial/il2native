// live: 1
// A context held by a static lets go of its type array and both caches at once: the array dies, and its elements
// survive it one by one (each held by the next one's Base). The first survivor is adopted by the next, whose own owner
// is still the dying array, and its reference to the context turned into an up-reference through that array: the next
// held the dying array and kept it as its owner, and the walk of the up-reference later read the freed array (the
// checked build trapped, the shipped build read and wrote freed memory). Found by impl-5-split (shift 5, c738).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Context
{
    public TypeRec[] Types = new TypeRec[4];
    public Dictionary<TypeRec, Layout> Layouts = new();
    public Dictionary<string, Layout> ByName = new();
    public int Computed;
    public Layout LayoutOf(TypeRec t)
    {
        if (Layouts.TryGetValue(t, out var l)) return l;
        Computed++;
        l = new Layout { Type = t, Size = 8 + 4 * t.Name.Length, Base = t.Base != null ? LayoutOf(t.Base) : null };
        Layouts[t] = l;
        ByName[t.Name] = l;
        return l;
    }
}
class TypeRec { public Context Ctx; public TypeRec Base; public string Name; }
class Layout { public TypeRec Type; public Layout Base; public int Size; }

class Node : Tracked { public Node Next; public Layout Layout; public TypeRec Type; public Body Body; }
class Body : Tracked { public Node First; public Dictionary<TypeRec, Node> FirstUse = new(); }

static class P
{
    static Context s_ctx;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Context Open()
    {
        var c = new Context();
        for (int t = 0; t < c.Types.Length; t++) c.Types[t] = new TypeRec { Ctx = c, Name = "T" + new string('x', t), Base = t > 0 ? c.Types[t - 1] : null };
        return c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Phase(Context c, int phase)
    {
        int size = 0;
        for (int k = 0; k < 3; k++)
        {
            var b = new Body();
            Node prev = null;
            for (int i = 0; i <= phase + k; i++)
            {
                var t = c.Types[(i + phase) % c.Types.Length];
                var n = new Node { Type = t, Layout = c.LayoutOf(t), Body = b };
                b.FirstUse.TryAdd(t, n);
                if (prev != null) prev.Next = n; else b.First = n;
                prev = n;
            }
            for (var n = b.First; n != null; n = n.Next) size += n.Layout.Size + (c.ByName.TryGetValue(n.Type.Name, out var w) && w == n.Layout ? 1 : 0);
        }
        return size;
    }

    static int Settle()
    {
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        return Tracked.Live;
    }

    static void Main()
    {
        s_ctx = Open();
        foreach (var t in s_ctx.Types) s_ctx.LayoutOf(t);
        for (int phase = 0; phase < 0; phase++)
            Console.WriteLine($"phase {phase}: size {Phase(s_ctx, phase)}, work objects live after it: {Settle()}");
        Console.WriteLine(s_ctx.Computed + " layouts");
        s_ctx.Types = null; s_ctx.Layouts = null; s_ctx.ByName = null;
        Console.WriteLine("at the end: " + Settle());
    }
}
