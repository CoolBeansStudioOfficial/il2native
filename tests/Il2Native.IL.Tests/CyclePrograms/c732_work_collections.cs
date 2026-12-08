// live: 1
// The work pattern (c730) through the library's collections on both sides (docs/design/SHIFT-5.md 2.4, canonical code): the type
// system keeps its types in a List and a Dictionary by name; the work side keeps its nodes in Lists, its bodies in a Dictionary keyed
// by type-system methods, and the types it saw in a HashSet. The collections are the same canonical code on both sides; what a
// work collection holds must not be read as what a type-system collection can hold.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Context { public List<TypeRec> Types = new(); public Dictionary<string, TypeRec> ByName = new(); public int Total; }
class TypeRec { public Context Ctx; public List<MethodRec> Methods = new(); public string Name; }
class MethodRec { public TypeRec Owner; public string Name; public List<TypeRec> Uses = new(); }

class Node : Tracked { public Body Body; public List<Node> Uses = new(); public MethodRec Callee; }
class Body : Tracked { public List<Node> Nodes = new(); public MethodRec Method; public HashSet<TypeRec> Seen = new(); }
class Compiler : Tracked { public Dictionary<MethodRec, Body> Bodies = new(); public Queue<MethodRec> Work = new(); public Context Ctx; }

static class P
{
    static Context s_ctx;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Context Open()
    {
        var c = new Context();
        for (int t = 0; t < 5; t++)
        {
            var tr = new TypeRec { Ctx = c, Name = "T" + t };
            c.Types.Add(tr); c.ByName[tr.Name] = tr;
            for (int k = 0; k < 3; k++) tr.Methods.Add(new MethodRec { Owner = tr, Name = tr.Name + "::M" + k });
        }
        foreach (var t in c.Types) foreach (var m in t.Methods) m.Uses.Add(c.ByName["T" + (m.Name.Length % 5)]);
        return c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Body Lower(Compiler comp, MethodRec m, int size)
    {
        var b = new Body { Method = m };
        for (int i = 0; i < size; i++)
        {
            var n = new Node { Body = b, Callee = m.Owner.Methods[i % m.Owner.Methods.Count] };
            if (b.Nodes.Count > 0) { n.Uses.Add(b.Nodes[^1]); b.Nodes[^1].Uses.Add(n); }
            b.Nodes.Add(n);
            b.Seen.Add(n.Callee.Owner);
            foreach (var u in n.Callee.Uses) b.Seen.Add(u);
            if (!comp.Bodies.ContainsKey(n.Callee) && n.Callee != m) comp.Work.Enqueue(n.Callee);
        }
        comp.Bodies[m] = b;
        return b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Phase(Context c, int phase)
    {
        var comp = new Compiler { Ctx = c };
        comp.Work.Enqueue(c.ByName["T" + phase].Methods[0]);
        while (comp.Work.Count > 0)
        {
            var m = comp.Work.Dequeue();
            if (comp.Bodies.ContainsKey(m)) continue;
            var b = Lower(comp, m, 3 + phase);
            c.Total += b.Nodes.Count + b.Seen.Count;
        }
        return comp.Bodies.Count;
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
            Console.WriteLine($"phase {phase}: {Phase(s_ctx, phase)} bodies, work objects live after it: {Settle()}");
        Console.WriteLine(s_ctx.Total);
        s_ctx.Types = null; s_ctx.ByName = null;
        Console.WriteLine("at the end: " + Settle());
    }
}
