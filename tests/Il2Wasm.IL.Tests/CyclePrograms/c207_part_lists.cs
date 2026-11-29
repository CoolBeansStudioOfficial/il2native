// live: 0
// Parts held in a List (MEMORY-IR 5.2): a node with a Parent field and a list of children, built, moved, removed from and let
// go the ways a scene tree is. Every Add is of a part whose Parent was just set to the owner (a builder's result, or the
// field stored before the Add), so the Parent field is not counted while the child is in its parent's list and nothing else
// holds it; a holder of a child keeps its parents, as under .NET; and what was cut off is freed (the live count is checked).
using System;
using System.Collections.Generic;

sealed class Node
{
    public Node? Parent;
    public List<Node> Kids = new();
    public string Name;
    public int Id;
    public Node(string name, int id) { Name = name; Id = id; }
}

static class Program
{
    static int s_ids;
    static Node? s_root;

    static Node Make(Node? parent, int depth, int fan)
    {
        var n = new Node("n" + s_ids, s_ids++) { Parent = parent };
        if (depth > 0) for (int i = 0; i < fan; i++) n.Kids.Add(Make(n, depth - 1, fan));
        return n;
    }

    static int Sum(Node n) { int s = n.Id; foreach (var k in n.Kids) s += Sum(k); return s; }

    static string Path(Node n) => n.Parent == null ? n.Name : Path(n.Parent) + "/" + n.Name;

    static void Moves()
    {
        var root = Make(null, 3, 3);
        var a = root.Kids[0].Kids[0]; var b = root.Kids[2].Kids[1];
        // the last child of a moved to b: removed first, its Parent set, then added
        var moved = a.Kids[a.Kids.Count - 1];
        a.Kids.RemoveAt(a.Kids.Count - 1);
        moved.Parent = b; b.Kids.Add(moved);
        Console.WriteLine(Path(moved) + " " + Sum(root));
        // a child replaced by a new one
        root.Kids[1] = Make(root, 2, 2);
        Console.WriteLine(Sum(root));
        // removed by value, and the ones left
        var victim = root.Kids[2];
        root.Kids.Remove(victim);
        Console.WriteLine(root.Kids.Count + " " + Path(victim) + " " + (victim.Kids.Count > 0 ? Path(victim.Kids[0]) : "-"));
    }

    static void Holders()
    {
        var root = Make(null, 3, 2);
        var leaf = root.Kids[1].Kids[0].Kids[1];
        root = null;                                        // the tree is let go while a leaf is kept: its parents stay
        Console.WriteLine(Path(leaf));
        var up = leaf.Parent!;
        leaf = null;
        Console.WriteLine(Path(up));
    }

    static void Clears()
    {
        var root = Make(null, 2, 3);
        var kept = root.Kids[2];
        root.Kids.Clear();                                  // the children are no longer the root's, and kept still refers to it
        Console.WriteLine(root.Kids.Count + " " + Path(kept) + " " + Sum(kept));
        root = null;
        Console.WriteLine(Path(kept));
    }

    static void Enumerating()
    {
        s_root = Make(null, 2, 3);
        int seen = 0;
        foreach (var k in s_root.Kids)
        {
            s_root = null;                                  // the owner goes while its list is being walked
            seen += k.Parent!.Kids.Count + k.Id;
        }
        Console.WriteLine(seen);
    }

    static void Churn()
    {
        for (int i = 0; i < 200; i++)
        {
            var r = Make(null, 2, 3);
            var x = r.Kids[i % 3];
            r.Kids[i % 3] = Make(r, 1, 2);
            r.Kids.RemoveAt(0);
            if (i % 7 == 0) { var to = r.Kids[0]; x.Parent = to; to.Kids.Add(x); }
            s_ids += Sum(r) & 1;
        }
    }

    static void Main()
    {
        Moves(); Holders(); Clears(); Enumerating(); Churn();
        Console.WriteLine(s_ids);
    }
}
