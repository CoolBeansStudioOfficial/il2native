// live: 0
// The long-lived-context pattern behind the self-compile's A->B edge (Lower/Preinit/Emit.cs: IlContext.PreinitState holds the
// PreinitManager, which holds `(x, s) => ImplementationOn(ctx, x, s)`): a Context holds `object State`, set to a Manager; the
// Manager holds a Func<Work, int, int> made by a lambda that calls a static method and so captures only the context. Elsewhere a
// Func<Work, int, int> of the same type is made from an instance method of each round's Work objects. Each round, Work objects
// point back at the context (Work.Ctx), form their own cycles (partners, and each one's Step delegate over itself), and are
// let go when the round's holder is dropped. Every round's Work objects are freed before the next (Tracked.Live is 0 after each
// round, as in .NET); the context lives on, and nothing of it leads back to a Work.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Context
{
    public object? State;
    public int Calls;
    public readonly string Name;
    public Context(string name) { Name = name; }
}

sealed class Manager
{
    public readonly Func<Work, int, int> Implementation;
    public Manager(Context ctx) { Implementation = (w, s) => Helper.ImplementationOn(ctx, w, s); }
}

static class Helper
{
    public static int ImplementationOn(Context ctx, Work w, int s) { ctx.Calls++; return w.Id * 2 + s + ctx.Name.Length; }
}

sealed class Work : Tracked
{
    public readonly int Id;
    public Context Ctx;
    public Work? Partner;
    public Func<Work, int, int>? Step;
    public Work(int id, Context ctx) { Id = id; Ctx = ctx; Step = Combine; }
    int Combine(Work other, int s) => Id + other.Id + s + (Partner?.Id ?? 0);
}

sealed class RoundHolder
{
    public List<Work>? Items = new();
}

static class Program
{
    static Manager ManagerOf(Context ctx) => (Manager)ctx.State!;

    static int Round(Context ctx, int round)
    {
        var holder = new RoundHolder();
        for (int i = 0; i < 12; i++)
        {
            var a = new Work(round * 100 + 2 * i, ctx);
            var b = new Work(round * 100 + 2 * i + 1, ctx);
            a.Partner = b; b.Partner = a;
            holder.Items!.Add(a); holder.Items.Add(b);
        }
        int sum = 0;
        foreach (var w in holder.Items!)
        {
            var f = (w.Id & 1) == 0 ? w.Step! : ManagerOf(w.Ctx).Implementation;
            sum += f(w.Partner!, round);
        }
        holder.Items = null;
        return sum;
    }

    static long Life(string name)
    {
        var ctx = new Context(name);
        ctx.State = new Manager(ctx);
        long total = 0;
        for (int r = 0; r < 12; r++)
        {
            total += Round(ctx, r);
            if (r % 4 == 3)
            {
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(name + " " + r + ": " + Tracked.Live + " work live, " + ctx.Calls + " calls");
            }
        }
        GC.KeepAlive(ctx);
        return total;
    }

    static void Main()
    {
        long total = 0;
        foreach (var name in new[] { "first", "second" }) total += Life(name);
        Console.WriteLine(total);
    }
}
