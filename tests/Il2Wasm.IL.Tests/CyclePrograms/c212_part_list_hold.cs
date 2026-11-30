// live: 0
// A list of parts held from outside holds its owner (MEMORY-IR 5.2, parts held by a List<P>): the owner is let go while a
// local, an enumerator, a second owner's field or a kept element refers to its list or to what is in it, and the parents of
// what is kept stay, as under .NET. Nothing is stranded afterwards: owner, list and elements go when the holder does (the live
// count is checked). Every case also holds an empty list, adds to it and takes from it while held.
using System;
using System.Collections.Generic;

sealed class Node
{
    public Node? Parent;
    public List<Node> Kids = new();
    public string Name;
    public Node(string name) { Name = name; }
}

static class Program
{
    static int s_ids;
    static List<Node>? s_keep;

    static Node Make(Node? parent, int depth, int fan)
    {
        var n = new Node("n" + s_ids++) { Parent = parent };
        if (depth > 0) for (int i = 0; i < fan; i++) n.Kids.Add(Make(n, depth - 1, fan));
        return n;
    }

    static string Path(Node n) => n.Parent == null ? n.Name : Path(n.Parent) + "/" + n.Name;

    // the 12-line case: the root is let go, its list is held, then an element of it, then one of that element's
    static void Held()
    {
        var root = Make(null, 3, 2);
        var list = root.Kids;
        root = null;
        var t1 = list[1];
        list = null;
        var l2 = t1.Kids;
        t1 = null;
        var leaf = l2[0];
        l2 = null;
        Console.WriteLine("Held " + Path(leaf));
    }

    // a chain read in one expression
    static void Chain()
    {
        var root = Make(null, 3, 2);
        var leaf = root.Kids[1].Kids[0].Kids[1];
        root = null;
        Console.WriteLine("Chain " + Path(leaf));
    }

    // the list held by a static: the owner goes, the list and its elements remain readable with their parents
    static void Static()
    {
        var root = Make(null, 2, 3);
        s_keep = root.Kids;
        root = null;
        int sum = 0;
        foreach (var k in s_keep) sum += k.Name.Length + k.Parent!.Name.Length + k.Kids.Count;
        Console.WriteLine("Static " + sum + " " + Path(s_keep[2]));
        s_keep = null;
    }

    // an enumerator holds the list while the owner is let go inside the loop (foreach with a write in the body keeps the enumerator)
    static void Enumerating()
    {
        var root = Make(null, 2, 3);
        int seen = 0;
        foreach (var k in root.Kids)
        {
            root = null;
            seen += k.Parent!.Kids.Count + k.Name.Length;
        }
        Console.WriteLine("Enumerating " + seen);
    }

    // an empty list held, then added to while held, then emptied while held, then the owner let go
    static void EmptyHeld()
    {
        var root = Make(null, 0, 0);
        var list = root.Kids;
        root.Kids.Add(new Node("x") { Parent = root });
        root.Kids.Add(new Node("y") { Parent = root });
        Console.WriteLine("EmptyHeld a " + list.Count);
        root.Kids.RemoveAt(0);
        root.Kids.Clear();
        Console.WriteLine("EmptyHeld b " + list.Count);
        var kid = new Node("z") { Parent = root };
        root.Kids.Add(kid);
        kid = null;
        root = null;
        Console.WriteLine("EmptyHeld c " + list.Count + " " + list[0].Parent!.Name);
    }

    // the list held while its owner replaces the field
    static Node Swapped(out List<Node> held)
    {
        var root = Make(null, 1, 2);
        held = root.Kids;
        return root;
    }

    static void Moves()
    {
        var root = Swapped(out var held);
        Console.WriteLine("Moves " + held.Count + " " + Path(held[1]));
        root = null;
        Console.WriteLine("Moves after " + held.Count + " " + Path(held[0]));
        held = null;
    }

    static void Main()
    {
        Held(); Chain(); Static(); Enumerating(); EmptyHeld(); Moves();
        for (int i = 0; i < 50; i++)
        {
            var r = Make(null, 2, 3);
            var l = r.Kids;
            var e = l[i % 3];
            r = null;
            if (i % 5 == 0) l = null;
            s_ids += e.Parent!.Kids.Count;
        }
        Console.WriteLine(s_ids);
    }
}
