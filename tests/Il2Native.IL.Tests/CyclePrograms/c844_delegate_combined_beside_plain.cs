// live: 0
// B8 (SHIFT-5.md 2.9, C4): two delegate types side by side, one combined (Action<int>: its lists are WithList's) and one never
// combined (Func<int, int>: no list). A Node holds both, each over itself, and a ring of nodes points round; a Hub combines
// every node's Action<int> and removes some again. The combined one's cycle and the plain one's are both freed with their
// group; the results, the invocation order and the list lengths are as .NET's.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Node : Tracked
{
    public readonly int Id;
    public Node? Next;
    public Func<int, int>? Map;
    public Action<int>? Tick;
    public int Ticks;
    public Node(int id) { Id = id; Map = Twice; Tick = OnTick; }
    int Twice(int x) => x * 2 + Id;
    void OnTick(int x) { Ticks += x; }
}

sealed class Hub : Tracked
{
    public Action<int>? All;
    public readonly List<Node> Nodes = new();
}

static class Program
{
    static long Round(int r)
    {
        var hub = new Hub();
        Node? first = null, prev = null;
        for (int i = 0; i < 6; i++)
        {
            var n = new Node(r * 10 + i);
            hub.Nodes.Add(n);
            hub.All += n.Tick;
            if (prev != null) prev.Next = n; else first = n;
            prev = n;
        }
        prev!.Next = first;
        hub.All!(r + 1);
        hub.All -= hub.Nodes[2].Tick;
        hub.All -= hub.Nodes[4].Tick;
        hub.All!(1);
        long sum = hub.All!.GetInvocationList().Length;
        foreach (var n in hub.Nodes) sum = sum * 5 + n.Map!(n.Ticks) % 1000;
        return sum;
    }

    static void Main()
    {
        long total = 0;
        for (int r = 0; r < 12; r++)
        {
            total = (total * 13 + Round(r)) % 1000000007;
            if (r % 4 == 3)
            {
                for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                Console.WriteLine(r + ": " + Tracked.Live + " live");
            }
        }
        Console.WriteLine(total);
    }
}
