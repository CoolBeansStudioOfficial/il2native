// live: 1
// A long-lived context object the entry method makes once (an immortal root: never freed before the program ends, and its type is
// left out of the cycle search) and rounds of objects that point at it and at each other, held in its cache for a while and let go:
// every round object is gone at the end, the context alone is left (Memory/Immortals.cs).
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Context { public Round Last; public List<Round> Cache = new(); public int N; public Dictionary<string, Round> ByName = new(); }

class Round : Tracked
{
    public Context Ctx; public Round Other; public Action Back;
    public Round(Context c) { Ctx = c; Back = () => Ctx.N++; }
}

static class P
{
    static void Main()
    {
        var ctx = new Context();
        for (int i = 0; i < 50; i++)
        {
            var a = new Round(ctx); var b = new Round(ctx);
            a.Other = b; b.Other = a;
            ctx.Last = a; ctx.Cache.Add(b); ctx.N++; ctx.ByName["r" + (i % 5)] = a;
            if (ctx.Cache.Count > 3) ctx.Cache.RemoveAt(0);
            a.Back();
        }
        ctx.Last = null; ctx.Cache.Clear(); ctx.ByName.Clear();
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(ctx.N);
        GC.KeepAlive(ctx);
    }
}
