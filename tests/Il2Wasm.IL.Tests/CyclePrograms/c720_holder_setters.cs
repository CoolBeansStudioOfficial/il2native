// live: 0
// Holder keys (docs/design/SHIFT-5.md 2.3): a base class's field set by one setter (Node.SetParent) for two subclasses. The long-lived
// side (TypeNode, held by a context that lives to the end of Run) only ever holds TypeNodes there; the work side (WorkNode: trees of
// parents and children, cycles) holds TypeNodes and WorkNodes. With one key for the field, the context's nodes would seem to reach the
// work nodes through it and both would be one group; split by the holder's type, each phase's work is freed when it is let go, while
// the context still lives.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

abstract class Node : Tracked
{
    public Node Parent;
    public string Name;
    public void SetParent(Node p) { Parent = p; }
}

sealed class TypeNode : Node { public List<TypeNode> Members = new(); }

sealed class WorkNode : Node
{
    public List<WorkNode> Children = new();
    public void Add(WorkNode c) { Children.Add(c); c.SetParent(this); }
}

sealed class Context
{
    public List<TypeNode> Types = new();
    public TypeNode Find(int i) => Types[i % Types.Count];
}

static class P
{
    static Context Make()
    {
        var ctx = new Context();
        TypeNode root = new() { Name = "root" };
        ctx.Types.Add(root);
        for (int i = 0; i < 6; i++)
        {
            var t = new TypeNode { Name = "t" + i };
            t.SetParent(root);
            root.Members.Add(t);
            ctx.Types.Add(t);
        }
        return ctx;
    }

    static int Phase(Context ctx, int n)
    {
        var top = new WorkNode { Name = "w" };
        top.SetParent(ctx.Find(n));
        for (int i = 0; i < 20; i++)
        {
            var w = new WorkNode { Name = "w" + i };
            top.Add(w);
            var leaf = new WorkNode();
            leaf.SetParent(ctx.Find(i));
            w.Children.Add(leaf);
        }
        int count = 0;
        foreach (var c in top.Children) if (c.Parent == top) count += c.Children.Count;
        return count;
    }

    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    static void Run()
    {
        var ctx = Make();
        int baseLive = Tracked.Live;
        for (int p = 0; p < 4; p++)
        {
            int c = Phase(ctx, p);
            Collect();
            Console.WriteLine($"phase {p}: {c}, work left {Tracked.Live - baseLive}");
        }
        Console.WriteLine(ctx.Types.Count + " " + ctx.Find(3).Parent.Name);
        GC.KeepAlive(ctx);
    }

    static void Main()
    {
        Run();
        Collect();
        Console.WriteLine("live " + Tracked.Live);
    }
}
