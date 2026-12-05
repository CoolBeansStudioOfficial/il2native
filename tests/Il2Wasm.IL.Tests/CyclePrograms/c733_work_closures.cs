// live: 1
// The work pattern (c730) with delegates on both sides (docs/design/SHIFT-5.md 2.4): the type system resolves its base types lazily
// through delegates that capture type-system objects; the work side keeps callbacks and closures that capture the context, the
// type system and the work objects themselves (a node's closure that refers to its node: a cycle through a delegate).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Context { public TypeRec[] Types = new TypeRec[4]; public Func<string, TypeRec> Lookup; public int Hits; public event Action<string> Logged; public void Log(string s) => Logged?.Invoke(s); public void Quiet() => Logged = null; }
class TypeRec { public Context Ctx; public Func<TypeRec> ResolveBase; public string Name; public TypeRec Base => ResolveBase?.Invoke(); }

class Node : Tracked { public Node Next; public Func<int> Eval; public Action<Node> Visit; public TypeRec Type; public int Count; }
class Body : Tracked { public Node First; public Action Done; public Func<TypeRec, bool> Filter; }

static class P
{
    static Context s_ctx;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Context Open()
    {
        var c = new Context();
        for (int t = 0; t < c.Types.Length; t++)
        {
            var tr = new TypeRec { Ctx = c, Name = "T" + t };
            int b = t - 1;
            tr.ResolveBase = () => b >= 0 ? c.Types[b] : null;
            c.Types[t] = tr;
        }
        c.Lookup = name => { c.Hits++; return Array.Find(c.Types, x => x.Name == name); };
        c.Logged += s => c.Hits += s.Length > 100 ? 1 : 0;
        return c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Body Lower(Context c, TypeRec t, int size)
    {
        var b = new Body();
        b.Filter = x => x.Base == t || x == t;
        Node prev = null;
        for (int i = 0; i < size; i++)
        {
            var n = new Node { Type = c.Lookup("T" + (i % c.Types.Length)) };
            int k = i;
            n.Eval = () => k + n.Count + (n.Next?.Count ?? 0);   // captures its own node
            n.Visit = m => { m.Count++; c.Hits++; };
            if (prev != null) prev.Next = n; else b.First = n;
            prev = n;
        }
        b.Done = () => { for (var n = b.First; n != null; n = n.Next) n.Visit(n); };
        return b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Phase(Context c, int phase)
    {
        int sum = 0;
        foreach (var t in c.Types)
        {
            var b = Lower(c, t, 3 + phase);
            b.Done();
            for (var n = b.First; n != null; n = n.Next) if (b.Filter(n.Type)) sum += n.Eval();
            c.Log("phase " + phase);
        }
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
            Console.WriteLine($"phase {phase}: sum {Phase(s_ctx, phase)}, work objects live after it: {Settle()}");
        Console.WriteLine(s_ctx.Hits);
        s_ctx.Types = null; s_ctx.Lookup = null; s_ctx.Quiet();
        Console.WriteLine("at the end: " + Settle());
    }
}
