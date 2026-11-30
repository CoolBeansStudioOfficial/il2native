// live: 0
// c082's shape with plain object fields instead of a List: a tree whose nodes refer to their children through fields (A, B), back to
// their parents and to the root (a cycle group), built in one method that returns a leaf read out of the chain
// `root.A.B.A`, so that the root is let go while the leaf is kept and its parents must stay (as under .NET), then read through
// the leaf, with the method inlined into its caller or not.
using System;

sealed class Node
{
    public Node? A, B, Parent, Root;
    public object? Tag;
    public string Name;
    public Node(string name) { Name = name; }
    public string Path() => Parent == null ? Name : Parent.Path() + "/" + Name;
    public int Count() { int n = 1; if (A != null) n += A.Count(); if (B != null) n += B.Count(); return n; }
}

static class Program
{
    static Node Build(string name, int depth)
    {
        var n = new Node(name);
        if (depth > 0)
        {
            var a = Build(name + "a", depth - 1); a.Parent = n; n.A = a; a.Tag = n;
            var b = Build(name + "b", depth - 1); b.Parent = n; n.B = b; b.Tag = n;
        }
        return n;
    }

    static void SetRoot(Node n, Node root) { n.Root = root; if (n.A != null) SetRoot(n.A, root); if (n.B != null) SetRoot(n.B, root); }

    static Node HeldLeaf()
    {
        var root = Build("r", 4);
        SetRoot(root, root);
        return root.A!.B!.A!;
    }

    static Node HeldLeaf2(int k)
    {
        var root = Build("q", 3);
        SetRoot(root, root);
        var x = root.B!;
        return k == 0 ? x.A!.A! : x.B!.B!;
    }

    static void Main()
    {
        var leaf = HeldLeaf();
        Console.WriteLine(leaf.Path());
        Console.WriteLine(leaf.Root!.Count());
        Console.WriteLine(((Node)leaf.Tag!).Name + " " + (leaf.Parent!.A != null));
        var l2 = HeldLeaf2(0); var l3 = HeldLeaf2(1);
        Console.WriteLine(l2.Path() + " " + l3.Path() + " " + l2.Root!.Count() + " " + l3.Root!.Count());
        leaf = null;
        Console.WriteLine(l2.Path());
        l2 = null;
        Console.WriteLine(l3.Path());
    }
}
