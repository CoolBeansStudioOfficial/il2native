// live: 0
// c082's failing shape, reduced (found with inline frames: the callee facts an inlined body carries named a root by the callee's node
// number, which in the caller is some other node, so the wrong value was kept alive for a borrowed chain and the right one released at its first
// element): a leaf read out of a chain through the lists of a tree whose nodes refer to their parents and to the root, the root let go,
// then two loops that make and free other nodes of the type (the tree is a group), then the leaf's parents read.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

sealed class Node
{
    public static int Made, Live;
    public readonly string Name;
    public Node? Parent;
    public object? Tag;
    public Node? Root;
    public readonly List<Node> Kids = new();
    public Node(string name) { Name = name; Made++; Live++; }
    public Node Add(Node c) { c.Parent = this; Kids.Add(c); return c; }
    public Node AddAfter(Node c) { Kids.Add(c); c.Parent = this; return c; }
    public string Path() => Parent == null ? Name : Parent.Path() + "/" + Name;
    public int Count() { int n = 1; foreach (var k in Kids) n += k.Count(); return n; }
}

sealed class Ring
{
    public Ring? Next, Prev;
    public int V;
}

static class Program
{
    static Node Build(string name, int width, int depth)
    {
        var n = new Node(name);
        if (depth > 0)
            for (int i = 0; i < width; i++)
            {
                var c = Build(name + i, width, depth - 1);
                if ((i & 1) == 0) n.Add(c); else n.AddAfter(c);
                c.Tag = n;
            }
        return n;
    }

    static void SetRoot(Node n, Node root) { n.Root = root; foreach (var k in n.Kids) SetRoot(k, root); }

    static Node HeldLeaf()
    {
        // the tree is let go while one leaf is kept: the leaf's parents must stay, up to the root
        var root = Build("r", 3, 3);
        SetRoot(root, root);
        return root.Kids[1].Kids[2].Kids[0];
    }

    static void Main()
    {
        var leaf = HeldLeaf();
        Console.WriteLine(leaf.Path());
        Console.WriteLine(leaf.Root!.Count());

        var keep = new Node("k");
        long seen = 0;
        for (int i = 0; i < 20000; i++)
        {
            var s = keep.Add(new Node("s"));
            for (int j = 0; j < 4; j++) s.Add(new Node("g")).Tag = s;
            if (keep.Kids.Count > 8) { seen += keep.Kids[0].Kids.Count; keep.Kids.RemoveAt(0); }
        }
        Console.WriteLine(keep.Count() + " " + seen);

        Ring first = new Ring { V = 0 }, last = first;
        for (int i = 1; i < 1000; i++) { var r = new Ring { V = i, Prev = last }; last.Next = r; last = r; }
        last.Next = first; first.Prev = last;
        int sum = 0;
        for (var r = first.Prev!; r != first; r = r.Prev!) sum += r.V;
        Console.WriteLine(sum);

        Console.WriteLine(leaf.Root!.Kids[0].Kids[0].Path());
    }
}
