// An owned entry of a method that copies a node whole (MemberwiseClone) must keep the node until the copy has counted the references it holds: Roslyn WithSuppression on a fresh bound node, whose child was freed by the original's early release (a garbage reference in retain_contents).
// IL2NATIVE_BULK_IDIOM_BREAK=1 (Memory/Idioms.cs BulkCopies broken: the original not kept to the copy's end) is that bug: the
// checked build stops at the freed child.
using System;

class Node
{
    public bool Suppressed;
    public Node? Receiver;
    public string? Text;
    public Node WithSuppression(bool suppress = true)
    {
        if (Suppressed == suppress) return this;
        var result = (Node)MemberwiseClone();
        result.Suppressed = suppress;
        return result;
    }
}

sealed class Inner : Node { public Inner(Node r, string t) { Receiver = r; Text = t; } }
sealed class Leaf : Node { public Leaf(string t) { Text = t; } }

static class Program
{
    static Node Bind(int depth)
    {
        if (depth == 0) return new Leaf("t0");
        return new Inner(Bind(depth - 1), "t" + depth);
    }

    static Node BindSuppress()
    {
        var expr = Bind(1);
        return expr.WithSuppression();
    }

    static void Main()
    {
        int sum = 0;
        for (int i = 0; i < 1; i++)
        {
            var n = BindSuppress();
            var l = n.Receiver;
            sum += n.Text!.Length + (l?.Text?.Length ?? 0);
        }
        Console.WriteLine(sum);
    }
}
