// live: 4
// FieldInfo.SetValue is reached, but only for Config's fields (the type flow follows typeof(Config)): reflection cannot set
// a field of Tree, so Tree's hubs are not closed by it and its proofs stand (a tree whose leaves are new objects stored down
// from the root: acyclic, plain counted stores). A long-lived root replaces its leaves again and again: every replaced leaf
// is freed at once, as .NET's collector frees it; the root, its two last leaves and the config are left. With every field
// hub closed (IL2NATIVE_NO_REFLECT_SCOPE=1, the rule before the scope) Tree is cycle-capable (Memory/ReflectWrites.cs,
// docs/design/SHIFT-5.md 2.1).
using System;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Config : Tracked { public string Name = "none"; public int Level; public object Tag; }
class Tree : Tracked { public Tree L, R; public int V; public Tree(int v) { V = v; } }

static class P
{
    static Config s_cfg = new Config();
    static Tree s_root = new Tree(-1);

    static void Grow(Tree root, int i)
    {
        root.L = new Tree(i);
        root.R = new Tree(-i);
    }

    static void Main()
    {
        typeof(Config).GetField("Name")!.SetValue(s_cfg, "set by reflection");
        typeof(Config).GetField("Level")!.SetValue(s_cfg, 7);
        typeof(Config).GetField("Tag")!.SetValue(s_cfg, "a tag");
        for (int i = 0; i < 50; i++) Grow(s_root, i);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        Console.WriteLine(s_root.L.V + " " + s_root.R.V);
        Console.WriteLine(s_cfg.Name + " " + s_cfg.Level + " " + s_cfg.Tag);
    }
}
