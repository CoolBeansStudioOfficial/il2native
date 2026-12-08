// Borrows over a loop's phi (Memory/Borrows.cs Phi, LocalBorrows): `n = n.Next` walks a list without counting each node,
// as long as nothing stores into Next while the walk's values are live. Here the walk cuts the list behind the node it
// stands on, then reads the node it cut off after an object of the same size is made.
// IL2NATIVE_NO_LOCAL_BORROWS=1: the same output.
// IL2NATIVE_LOCAL_BORROWS_BREAK=1 (the group without the Next key) lets the cut node go at the store: the read sees a
// freed node.
using System;
using System.Runtime.CompilerServices;

sealed class Node { public Node? Next; public string Tag; public long V; public Node(int v) { V = v; Tag = "node" + v; } }
sealed class Junk { public Node? A; public string S = "junk"; public long V; }

static class Program
{
    static Node? s_head;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Junk MakeJunk(int v) { var j = new Junk(); for (int i = 0; i < 1; i++) j.V = -v; return j; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Cut(Node head, int at)
    {
        var n = head;
        while (n.Next != null)
        {
            var next = n.Next;
            if (next.V == at)
            {
                n.Next = null;
                var j = MakeJunk(at);
                string r = next.Tag + " " + j.V;
                return r + " " + head.Tag;
            }
            n = next;
        }
        return "none";
    }

    static int Main(string[] args)
    {
        for (int round = 0; round < 3; round++)
        {
            Node? head = null;
            for (int i = 8; i >= 1; i--) head = new Node(i + args.Length) { Next = head };
            s_head = head;
            Console.WriteLine(Cut(head!, 5 + round));
            int count = 0;
            for (var p = s_head; p != null; p = p.Next) count++;
            Console.WriteLine("left " + count);
        }
        s_head = null;
        return 0;
    }
}
