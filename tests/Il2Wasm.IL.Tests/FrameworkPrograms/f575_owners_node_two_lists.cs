// Shift 2's uniqueness: a node linked into two hand-written lists is in two heap slots (one list's Next and the other's
// Head), so both keys are Shared; a change through one list is seen walking the other. A list's own count holder, made
// once per list and stored once, stays Unique.
// owners: shared Node.Next, Chain.Head
// owners: unique Chain.Stats
using System;

sealed class Node { public int V; public Node? Next; public Node(int v) { V = v; } }
sealed class Stats { public int Adds; }
sealed class Chain
{
    public Node? Head;
    public Stats Stats = new();
    public void Push(Node n) { n.Next = Head; Head = n; Stats.Adds++; }
    public int Sum() { int s = 0; for (var n = Head; n != null; n = n.Next) s += n.V; return s; }
}

static class Program
{
    static void Main()
    {
        var one = new Chain();
        var two = new Chain();
        for (int i = 1; i <= 3; i++) one.Push(new Node(i));
        var shared = new Node(100);
        one.Push(shared);
        two.Push(new Node(7));
        two.Head!.Next = shared;
        shared.V = 1000;
        Console.WriteLine(one.Sum() + " " + two.Sum() + " " + one.Stats.Adds + " " + two.Stats.Adds);
    }
}
