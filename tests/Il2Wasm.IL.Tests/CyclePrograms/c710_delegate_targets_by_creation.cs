// live: 0
// Delegate targets by creation (docs/design/SHIFT-5.md 2.2a): two delegates of one type, Func<int, int>, made at different sites.
// The context is given one over a long-lived Manager; each Job holds one over itself, points at its partner (a cycle of Jobs) and,
// once attached, at the context. Nothing of the context leads back to a Job: only the delegate type is shared. Each round's Jobs
// are freed when the round lets go of them, while the context lives on (Tracked.Live is 0 after each round, as in .NET).
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Manager { public int Count; public int Bump(int x) => Count += x; }

sealed class Context
{
    public Func<int, int>? Hook;
    public readonly string Name;
    public Context(string name) { Name = name; }
}

sealed class Job : Tracked
{
    public readonly int Id;
    public Func<int, int>? Step;
    public Job? Partner;
    public Context? Ctx;
    public Job(int id) { Id = id; Step = x => x + Id + (Partner?.Id ?? 0); }
}

static class Program
{
    static void Attach(List<Job> jobs, Context ctx) { foreach (var j in jobs) j.Ctx = ctx; }

    static int Round(Context ctx, int round)
    {
        var jobs = new List<Job>();
        for (int i = 0; i < 20; i++)
        {
            var a = new Job(round * 100 + 2 * i); var b = new Job(round * 100 + 2 * i + 1);
            a.Partner = b; b.Partner = a;
            jobs.Add(a); jobs.Add(b);
        }
        Attach(jobs, ctx);
        int sum = 0;
        foreach (var j in jobs) sum += j.Step!(1) + j.Ctx!.Hook!(1) + j.Ctx.Name.Length;
        return sum;
    }

    static long Life(Manager m, string name)
    {
        var ctx = new Context(name);
        ctx.Hook = m.Bump;
        long total = 0;
        for (int r = 0; r < 20; r++)
        {
            total += Round(ctx, r);
            if (r % 5 == 4)
            {
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(name + " " + r + ": " + Tracked.Live + " jobs live");
            }
        }
        GC.KeepAlive(ctx);
        return total;
    }

    static void Main()
    {
        var m = new Manager();
        long total = 0;
        foreach (var name in new[] { "first", "second" }) total += Life(m, name);
        Console.WriteLine(total + " " + m.Count);
    }
}
