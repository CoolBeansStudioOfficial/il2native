// The drop check (runtime, Rt.Dropped): a cycle group's member left with no owner and no reference from outside is tried
// with what it owns; the trial destroys them only when no code holds any of them. Here a subtree is cut from its root
// while the code still holds its top in a local, so the trial must leave it, and the code reads it after the cut.
// IL2NATIVE_DROP_CHECK_BREAK=1 (the rule broken: a trial whose members code holds taken as dead too) destroys the subtree
// at the cut: the reads after it see freed objects (poisoned in the checked build, reused in the shipped one).
using System;
using System.Runtime.CompilerServices;

sealed class Tree
{
    public Tree? Parent, Child;
    public string Name;
    public Tree(string n) => Name = n;
}

static class P
{
    // (links made through a method whose arguments are not fresh, so no store is proven: Tree is cycle-capable)
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Tree Pass(Tree t) => t;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Link(Tree parent, Tree child)
    {
        child.Parent = parent;
        parent.Child = child;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Tree Build(string name)
    {
        var root = new Tree(name);
        var c = new Tree(name + ".child");
        Link(Pass(root), Pass(c));
        Link(Pass(c), Pass(new Tree(name + ".grandchild")));
        return root;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Cut(string name)
    {
        var root = Build(name);
        var keep = root.Child!;
        root.Child = null;
        keep.Parent = null;
        var junk = new Tree[8];
        for (int i = 0; i < junk.Length; i++) junk[i] = new Tree("junk");
        return keep.Name + " > " + keep.Child!.Name + " (" + root.Name + ", " + junk[3].Name + ")";
    }

    static void Main()
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Cut(i == 0 ? "zero" : i == 1 ? "one" : "two"));
        GC.Collect();
        Console.WriteLine("done");
    }
}
