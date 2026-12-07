// live: 0
// Holder keys in shared canonical code (docs/design/SHIFT-5.md 2.4): one generic class, Cell<T>, whose Value is set by its constructor and
// by a setter, both analysed once as Cell<__Canon>. Cell<Work> objects close cycles (work -> cell -> work); Cell<Name> objects, kept by a
// context that lives on, never hold work. The store in canonical code writes the key of the instantiated holder its receiver is, so each
// instantiation's cells hold their own; every work object and its cells are freed phase by phase.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Cell<T> : Tracked where T : class
{
    public T Value;
    public Cell<T> Next;
    public Cell(T v) { Value = v; }
    public void Set(T v) { Value = v; }
    public void Chain(Cell<T> n) { Next = n; }
}

sealed class SubCell<T> : Cell<T> where T : class { public SubCell(T v) : base(v) { } }

sealed class Work : Tracked { public Cell<Work> Mine; public List<Cell<Work>> Seen = new(); public int Id; }
sealed class Name { public string Text; public Name(string t) { Text = t; } }

sealed class Context { public List<Cell<Name>> Names = new(); }

static class P
{
    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    static int Phase(Context ctx, int n)
    {
        var all = new List<Work>();
        Cell<Work> last = null;
        for (int i = 0; i < 10; i++)
        {
            var w = new Work { Id = n * 10 + i };
            w.Mine = i % 2 == 0 ? new Cell<Work>(w) : new SubCell<Work>(null);
            if (i % 2 == 1) w.Mine.Set(w);
            if (last != null) { w.Mine.Chain(last); last.Value.Seen.Add(w.Mine); }
            last = w.Mine;
            all.Add(w);
        }
        int sum = 0;
        foreach (var w in all) if (w.Mine.Value == w) sum += w.Id + w.Seen.Count;
        sum += ctx.Names[n % ctx.Names.Count].Value.Text.Length;
        return sum;
    }

    static void Run()
    {
        var ctx = new Context();
        for (int i = 0; i < 3; i++)
        {
            var c = i == 1 ? new SubCell<Name>(new Name("sub" + i)) : new Cell<Name>(new Name("n" + i));
            if (i == 2) c.Set(new Name("set" + i));
            if (ctx.Names.Count > 0) c.Chain(ctx.Names[^1]);
            ctx.Names.Add(c);
        }
        int baseLive = Tracked.Live;
        for (int p = 0; p < 3; p++)
        {
            int s = Phase(ctx, p);
            Collect();
            Console.WriteLine($"phase {p}: {s}, work left {Tracked.Live - baseLive}");
        }
        foreach (var c in ctx.Names) Console.WriteLine(c.GetType().Name + " " + c.Value.Text + " " + (c.Next?.Value.Text ?? "-"));
        GC.KeepAlive(ctx);
    }

    static void Main()
    {
        Run();
        Collect();
        Console.WriteLine("live " + Tracked.Live);
    }
}
