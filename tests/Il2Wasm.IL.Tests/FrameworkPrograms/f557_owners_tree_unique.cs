// Shift 2's uniqueness: a tree built from fresh nodes, each stored once into its parent, keeps its child keys Unique; an
// index array that also holds every node makes the index's elements Shared, and so the nodes' child slots too, since an
// object in the index is also in its parent's slot. The output walks both.
// owners: unique Leaf.Label
// owners: shared Branch.Left, Branch[]
using System;

sealed class Label { public string Text; public Label(string t) { Text = t; } }
sealed class Leaf { public Label Label; public Leaf(int i) { Label = new Label("leaf" + i); } }
sealed class Branch { public Branch? Left; public Branch? Right; public Leaf? Leaf; public int Depth; }

static class Program
{
    static Branch[] s_index = new Branch[64];
    static int s_count;

    static Branch Build(int depth)
    {
        var b = new Branch { Depth = depth };
        s_index[s_count++] = b;
        if (depth == 0) { b.Leaf = new Leaf(s_count); return b; }
        b.Left = Build(depth - 1);
        b.Right = Build(depth - 1);
        return b;
    }

    static int Leaves(Branch b) => b.Leaf != null ? b.Leaf.Label.Text.Length : Leaves(b.Left!) + Leaves(b.Right!);

    static void Main()
    {
        var root = Build(4);
        s_index[3].Depth = 99;
        Console.WriteLine(Leaves(root) + " " + s_count + " " + root.Left!.Left!.Left!.Depth);
    }
}
