// Part lists (Memory/Groups.cs): a node's children held in a List, each with a Parent field set to the node before it is
// added, are its parts: the Parent field is not counted while the child is in the list. Here the child is added first
// and its Parent set after, so the list is not a part list, the fields are counted, and the trees are collected as a
// cycle group when let go.
// IL2NATIVE_PART_LISTS_BREAK=1 (the rule broken: a list taken as a part list though no Parent store is shown to come
// before the Add) gets the counts wrong: the trees are never freed, and the exit check finds objects that no static
// reaches.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

sealed class Tree
{
    public Tree? Parent;
    public readonly List<Tree> Kids = new();
    public int Size;
    public Tree(int s) => Size = s;
}

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Adopt(Tree owner, Tree child)
    {
        owner.Kids.Add(child);
        child.Parent = owner;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Build(int n)
    {
        var root = new Tree(0);
        for (int i = 1; i <= n; i++)
        {
            var c = new Tree(i);
            Adopt(root, c);
            Adopt(c, new Tree(i * 10));
        }
        long sum = 0;
        foreach (var k in root.Kids) sum += k.Size + k.Kids[0].Size + k.Kids[0].Parent!.Parent!.Size;
        // (a subtree cut off and held, then let go)
        var cut = root.Kids[0];
        root.Kids.RemoveAt(0);
        cut.Parent = null;
        sum += cut.Kids[0].Size;
        return sum;
    }

    static void Main()
    {
        Console.WriteLine(Build(3));
        Console.WriteLine(Build(20));
        GC.Collect();
        Console.WriteLine("done");
    }
}
