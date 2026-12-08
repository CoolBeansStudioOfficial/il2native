// live: 1
// The work pattern (c730) as il2native's own driver has it (Lower/IlCompiler.cs's RoundHolder; docs/design/SHIFT-5.md 2.5): a holder keeps
// one compiler at a time and replaces it each round; a compiler keeps its bodies and a per-round state object that it also parks in
// the context's object-typed slot while the round runs (as IlContext.PreinitState holds the PreinitManager). The parked state holds
// only type-system objects and values; when the round ends the slot is cleared and the holder lets the compiler go: the round's
// objects are freed before the next round starts.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Context { public List<MethodRec> Methods = new(); public object PreinitState; public int Rounds; }
class MethodRec { public Context Ctx; public string Name; public MethodRec Calls; }
class PreinitState : Tracked { public Dictionary<MethodRec, int> Values = new(); public MethodRec Running; }

class Node : Tracked { public Node Next; public Body Body; public MethodRec Callee; }
class Body : Tracked { public Node First; public MethodRec Method; public Compiler Owner; }
class Compiler : Tracked
{
    public Context Ctx; public List<Body> Bodies = new(); public PreinitState Pre;
    public Compiler(Context c) { Ctx = c; Pre = new PreinitState(); c.PreinitState = Pre; }
    public void Finish() { if (Ctx.PreinitState == Pre) Ctx.PreinitState = null; }
}
class RoundHolder { public Compiler Current; public void Next(Compiler c) { Current?.Finish(); Current = c; } }

static class P
{
    static Context s_ctx;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Context Open()
    {
        var c = new Context();
        for (int i = 0; i < 5; i++) c.Methods.Add(new MethodRec { Ctx = c, Name = "M" + i });
        for (int i = 0; i < 5; i++) c.Methods[i].Calls = c.Methods[(i + 2) % 5];
        return c;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Round(RoundHolder holder, Context c, int round)
    {
        var comp = new Compiler(c);
        holder.Next(comp);
        var pre = (PreinitState)c.PreinitState;
        foreach (var m in c.Methods)
        {
            var b = new Body { Method = m, Owner = comp };
            Node prev = null;
            for (int i = 0; i <= round; i++)
            {
                var n = new Node { Body = b, Callee = i % 2 == 0 ? m.Calls : m };
                if (prev != null) prev.Next = n; else b.First = n;
                prev = n;
            }
            comp.Bodies.Add(b);
            pre.Running = m;
            pre.Values[m] = round + m.Name.Length;
        }
        c.Rounds++;
        return comp.Bodies.Count;
    }

    static int Settle()
    {
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        return Tracked.Live;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Run(Context c)
    {
        var holder = new RoundHolder();
        for (int round = 0; round < 4; round++)
        {
            int bodies = Round(holder, c, round);
            // (the previous round's compiler was let go when this one took its place; this round's is the holder's)
            Console.WriteLine($"round {round}: {bodies} bodies, work objects live: {Settle()}");
        }
        holder.Next(null);
        Console.WriteLine($"after the last round: {Settle()}");
    }

    static void Main()
    {
        s_ctx = Open();
        Run(s_ctx);
        Console.WriteLine(s_ctx.Rounds + " rounds " + (s_ctx.PreinitState == null));
        s_ctx.Methods = null;
        Console.WriteLine("at the end: " + Settle());
    }
}
