// live: 0
// c214 with arrays of children: a leaf read out of the chain root.Kids[1].Kids[2].Kids[0], the root let go, the leaf's parents read.
// live: 0
// c082's shape with plain object fields instead of a List: a tree whose nodes refer to their children through fields (A, B), back to
// their parents and to the root (a cycle group), built in one method that returns a leaf read out of the chain
// `root.A.B.A`, so that the root is let go while the leaf is kept and its parents must stay (as under .NET), then read through
// the leaf, with the method inlined into its caller or not.
using System;

sealed class Node
{
    public Node? Parent, Root; public Node[] Kids = new Node[0];
    public object? Tag;
    public string Name;
    public Node(string name) { Name = name; }
    public string Path() => Parent == null ? Name : Parent.Path() + "/" + Name;
    public int Count() { int n = 1; foreach (var k in Kids) n += k.Count(); return n; }
}

static class Program
{
    static Node Build(string name, int depth)
    {
        var n = new Node(name);
        if (depth > 0)
        {
            n.Kids = new Node[3];
            for (int i = 0; i < 3; i++) { var c = Build(name + i, depth - 1); c.Parent = n; n.Kids[i] = c; c.Tag = n; }
        }
        return n;
    }

    static void SetRoot(Node n, Node root) { n.Root = root; foreach (var k in n.Kids) SetRoot(k, root); }

    static Node HeldLeaf()
    {
        var root = Build("r", 4);
        SetRoot(root, root);
        return root.Kids[1].Kids[2].Kids[0];
    }

    static Node HeldLeaf2(int k)
    {
        var root = Build("q", 3);
        SetRoot(root, root);
        var x = root.Kids[2];
        return k == 0 ? x.Kids[0].Kids[1] : x.Kids[2].Kids[0];
    }

    static void Main()
    {
        var leaf = HeldLeaf();
        Console.WriteLine(leaf.Path());
        Console.WriteLine(leaf.Root!.Count());
        Console.WriteLine(((Node)leaf.Tag!).Name + " " + (leaf.Parent!.Kids.Length));
        var l2 = HeldLeaf2(0); var l3 = HeldLeaf2(1);
        Console.WriteLine(l2.Path() + " " + l3.Path() + " " + l2.Root!.Count() + " " + l3.Root!.Count());
        leaf = null;
        Console.WriteLine(l2.Path());
        l2 = null;
        Console.WriteLine(l3.Path());
    }
}
