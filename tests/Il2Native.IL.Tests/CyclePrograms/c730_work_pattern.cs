// live: 1
// The work pattern with no immortal root (docs/design/SHIFT-5.md 2.6, shift 5's split): a context that lives to the end (held by a
// static, made by a method that is not the entry, so Memory/Immortals.cs does not apply) holds a type system whose objects refer to
// each other in both directions; each phase makes work objects that point into the type system and at each other (cycles of their
// own) and lets them go. The work side and the type system are split in the type graph, so every phase's objects are a group of
// their own: all freed before the next phase starts. At the end the context lets its type system go; the context alone is left.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

// the type system
class Context { public Module[] Modules = new Module[2]; public TypeRec Object; public int Compiled; }
class Module { public Context Ctx; public TypeRec[] Types = new TypeRec[4]; public string Name; }
class TypeRec { public Module Module; public TypeRec Base; public MethodRec[] Methods = new MethodRec[2]; public string Name; }
class MethodRec { public TypeRec Owner; public string Name; }

// the work
class Node : Tracked { public Node Next, Prev; public Body Body; public MethodRec Target; public TypeRec Type; public int Value; }
class Body : Tracked { public Node[] Nodes; public Node First; public MethodRec Method; public Compiler Owner; }
class Compiler : Tracked { public Context Ctx; public Body Current; public Body[] Done = new Body[3]; }

static class P
{
    static Context s_ctx;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Context Open()
    {
        var c = new Context();
        for (int m = 0; m < 2; m++)
        {
            var mod = new Module { Ctx = c, Name = "m" + m };
            c.Modules[m] = mod;
            for (int t = 0; t < 4; t++)
            {
                var tr = new TypeRec { Module = mod, Name = mod.Name + ".T" + t, Base = c.Object };
                if (c.Object == null) c.Object = tr;
                mod.Types[t] = tr;
                for (int k = 0; k < 2; k++) tr.Methods[k] = new MethodRec { Owner = tr, Name = tr.Name + "::M" + k };
            }
        }
        return c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Body Lower(Compiler comp, MethodRec m, int size)
    {
        var b = new Body { Method = m, Owner = comp, Nodes = new Node[size] };
        Node prev = null;
        for (int i = 0; i < size; i++)
        {
            var n = new Node { Body = b, Target = m.Owner.Methods[i % 2], Type = m.Owner.Base ?? m.Owner, Value = i, Prev = prev };
            if (prev != null) prev.Next = n; else b.First = n;
            b.Nodes[i] = n;
            prev = n;
        }
        if (prev != null) prev.Next = b.First;   // a ring
        comp.Current = b;
        return b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Phase(Context c, int phase)
    {
        var comp = new Compiler { Ctx = c };
        int sum = 0;
        for (int m = 0; m < 2; m++)
            foreach (var t in c.Modules[m].Types)
                foreach (var mr in t.Methods)
                {
                    var b = Lower(comp, mr, 3 + phase);
                    comp.Done[(sum++) % 3] = b;
                    for (var n = b.First; ; n = n.Next) { c.Compiled += n.Value; if (n.Next == b.First) break; }
                }
        comp.Current = null;
        return sum;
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
        {
            int bodies = Phase(s_ctx, phase);
            Console.WriteLine($"phase {phase}: {bodies} bodies, work objects live after it: {Settle()}");
        }
        Console.WriteLine(s_ctx.Compiled + " " + s_ctx.Modules[1].Types[3].Methods[1].Name);
        s_ctx.Modules = null; s_ctx.Object = null;
        Console.WriteLine("at the end: " + Settle());
    }
}
