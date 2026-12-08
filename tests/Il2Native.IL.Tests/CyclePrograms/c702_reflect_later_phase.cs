// live: 3
// A reflected field of a long-lived object set to an object of a later phase: the object is kept for as long as the field
// holds it, as .NET keeps it, and the phases' other objects go. The context, its settings and the one phase object the
// setting holds are left.
using System;
using System.Collections.Generic;
using System.Reflection;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Settings : Tracked { public object Current; public string Label = ""; }
class Context : Tracked { public Settings Settings = new(); public List<Phase> Work = new(); }
class Phase : Tracked { public Context Ctx; public Phase Prev; public string Name; public Phase(Context c, string n) { Ctx = c; Name = n; } }

static class P
{
    static Context s_ctx = new Context();

    static void Main()
    {
        var ctx = s_ctx;
        var current = typeof(Settings).GetField("Current")!;
        var label = typeof(Settings).GetField("Label")!;
        Phase? prev = null;
        for (int i = 0; i < 6; i++)
        {
            var p = new Phase(ctx, "phase" + i) { Prev = prev };
            ctx.Work.Add(p);
            if (i == 4) { current.SetValue(ctx.Settings, p); label.SetValue(ctx.Settings, p.Name); }
            prev = null;
            ctx.Work.Clear();
        }
        ((Phase)ctx.Settings.Current!).Prev = null;
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(ctx.Settings.Label + " " + ((Phase)current.GetValue(ctx.Settings)!).Name);
    }
}
