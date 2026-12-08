// live: 1
// c584 with the table let go first: the ConditionalWeakTable's values are cut from their keys while the Dictionary still holds
// them, then the type array and the Dictionary go. Each value still holds its old key (an up-reference below it), a counted
// reference the failed check at the drop of the type array counted from outside; giving it back as the value dies must look
// at the keys' structure again. .NET frees everything but the context.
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
    public ConditionalWeakTable<TypeRec, Layout> Weak = new();
    public int Computed;
    public Layout LayoutOf(TypeRec t)
    {
        if (Layouts.TryGetValue(t, out var l)) return l;
        Computed++;
        l = new Layout { Type = t, Size = 8 + 4 * t.Name.Length, Base = t.Base != null ? LayoutOf(t.Base) : null };
        Layouts[t] = l;
        Weak.AddOrUpdate(t, l);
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
            for (var n = b.First; n != null; n = n.Next) size += n.Layout.Size + (c.Weak.TryGetValue(n.Type, out var w) && w == n.Layout ? 1 : 0);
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
        s_ctx.Weak = null; s_ctx.Types = null; s_ctx.Layouts = null;
        Console.WriteLine("at the end: " + Settle());
    }
}
