// live: 1
// The compiler-shaped pattern behind piece roots: a long-lived context holds a delegate (a Func field, as IlContext's preinit
// manager holds its implementation) and a sort key given as a method group (`OrderBy(Key)`, as StableKey.Of is given), and work
// objects of each phase are made, sorted, linked to each other and to the context, and let go. The method made only into
// delegates gets its parameter's exact types (Memory/TypeRoots.cs, rule 3) instead of object's cone, and every phase's work
// objects are freed before the next; the context alone is left.
using System;
using System.Collections.Generic;
using System.Linq;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Context : Tracked
{
    public Func<Work, Work, Work> Pick;
    public int Phases;
    public string LastKey = "";
}

class Work : Tracked
{
    public Context Ctx; public object Other; public string Name;
    public Work(Context c, string n) { Ctx = c; Name = n; }
}

static class P
{
    static string Key(object o) => o is Work w ? w.Name : "";
    static Work Larger(Work a, Work b) { a.Other = b; b.Other = a; return string.CompareOrdinal(a.Name, b.Name) >= 0 ? a : b; }

    static void Phase(Context ctx, int p)
    {
        var items = new List<Work>();
        for (int i = 0; i < 6; i++) items.Add(new Work(ctx, "w" + ((i * 7 + p) % 6)));
        var sorted = items.OrderBy(Key, StringComparer.Ordinal).ToList();
        var best = sorted.Aggregate(ctx.Pick);
        ctx.LastKey = Key(best);
        ctx.Phases++;
    }

    static readonly Context s_ctx = new Context();

    static void Main()
    {
        var ctx = s_ctx;
        ctx.Pick = Larger;
        for (int p = 0; p < 10; p++) Phase(ctx, p);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(ctx.Phases + " " + ctx.LastKey);
    }
}
