// live: 0
// Degenerate trees let go in one release: a chain of a million nodes that only grows Left, one that only grows Right, and a zigzag: a node's
// destruction loops on its last reference field (Right) and recurses on the others (Left), and the recursion is bounded by the depth
// counter and its deferred list (DestroyDepth.cs), so none of them overflows the stack. A count wrong either way is a leak (live: 0).
using System;

sealed class Node { public Node? Left, Right; public int Value; }

static class Program
{
    static long Count(Node? n)
    {
        long c = 0;
        // (iterative: the shape is a chain, or a zigzag of two)
        while (n != null) { c++; n = n.Left ?? n.Right; }
        return c;
    }

    static void Main()
    {
        const int N = 1_000_000;
        Node? left = null;
        for (int i = 0; i < N; i++) left = new Node { Left = left, Value = i };
        Console.WriteLine(Count(left));
        left = null;

        Node? right = null;
        for (int i = 0; i < N; i++) right = new Node { Right = right, Value = i };
        Console.WriteLine(Count(right));
        right = null;

        Node? zig = null;
        for (int i = 0; i < N; i++) zig = (i & 1) == 0 ? new Node { Left = zig, Value = i } : new Node { Right = zig, Value = i };
        Console.WriteLine(Count(zig));
        zig = null;

        // a balanced tree of 2^18 nodes and a comb (each node: a left leaf and a long right spine)
        Node Build(int d) => d == 0 ? new Node() : new Node { Left = Build(d - 1), Right = Build(d - 1) };
        var tree = Build(18);
        Console.WriteLine(tree.Left != null && tree.Right != null);
        tree = null;
        Node? comb = null;
        for (int i = 0; i < 300_000; i++) comb = new Node { Left = new Node(), Right = comb };
        Console.WriteLine(comb != null);
        comb = null;
        Console.WriteLine("done");
    }
}
