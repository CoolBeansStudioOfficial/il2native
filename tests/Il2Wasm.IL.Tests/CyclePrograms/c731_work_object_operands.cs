// live: 1
// The work pattern (c730) with object-typed operands on both sides (docs/design/SHIFT-5.md 2.2): a work node's operand is an `object`
// that holds a method, a type, a string or a boxed number of the type system; the type system's own `object` slots (an attribute's
// value, a constant) hold only type-system objects, strings and boxes. No object slot of the type system ever holds a work object, so
// the sides stay apart and every phase's objects are freed before the next.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Context { public TypeRec[] Types = new TypeRec[6]; public object Default; public long Sum; }
class TypeRec { public Context Ctx; public TypeRec Base; public MethodRec[] Methods = new MethodRec[2]; public object Attribute; public string Name; }
class MethodRec { public TypeRec Owner; public object Constant; public string Name; }

class Node : Tracked { public Node Next; public Node[] Args; public object X; public Body Body; }
class Body : Tracked { public Node First; public MethodRec Method; public object Tag; }

static class P
{
    static Context s_ctx;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Context Open()
    {
        var c = new Context { Default = "none" };
        for (int t = 0; t < c.Types.Length; t++)
        {
            var tr = new TypeRec { Ctx = c, Name = "T" + t, Base = t > 0 ? c.Types[0] : null };
            tr.Attribute = t % 3 == 0 ? (object)tr.Name : t % 3 == 1 ? (object)t : tr.Base;
            for (int k = 0; k < 2; k++) tr.Methods[k] = new MethodRec { Owner = tr, Name = tr.Name + "::M" + k, Constant = k == 0 ? (object)(t * 10 + k) : tr };
            c.Types[t] = tr;
        }
        return c;
    }

    static object Operand(MethodRec m, int i) => (i % 5) switch { 0 => m, 1 => m.Owner, 2 => m.Name, 3 => i, _ => m.Constant };

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Body Lower(MethodRec m, int size)
    {
        var b = new Body { Method = m, Tag = m.Owner.Attribute };
        Node prev = null;
        for (int i = 0; i < size; i++)
        {
            var n = new Node { X = Operand(m, i), Body = b, Args = new Node[2] };
            n.Args[0] = prev; n.Args[1] = n;   // an operand that is the node itself: a cycle
            if (prev != null) prev.Next = n; else b.First = n;
            prev = n;
        }
        return b;
    }

    static long Weigh(object x) => x switch { MethodRec m => m.Name.Length, TypeRec t => t.Name.Length * 2, string s => s.Length * 3, int i => i, _ => 0 };

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Phase(Context c, int phase)
    {
        int bodies = 0;
        foreach (var t in c.Types)
            foreach (var m in t.Methods)
            {
                var b = Lower(m, 4 + phase);
                for (var n = b.First; n != null; n = n.Next) c.Sum += Weigh(n.X);
                c.Sum += Weigh(b.Tag);
                bodies++;
            }
        return bodies;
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
        Console.WriteLine(s_ctx.Sum + " " + s_ctx.Default);
        s_ctx.Types = null;
        Console.WriteLine("at the end: " + Settle());
    }
}
