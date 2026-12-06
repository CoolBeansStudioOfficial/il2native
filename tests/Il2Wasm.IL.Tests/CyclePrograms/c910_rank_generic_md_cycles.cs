// live: 0
// Made md arrays of several ranks through the rank-generic template case (shift 4 piece C, lead 2026-12-06 203901): the program asks for a rank it
// computes, so every rank's __Canon template exists and their run-time cases are one. Each array is in a cycle with its elements (a node holds the
// array, the array holds the nodes), copied into another array of its rank (Array.Copy), partly cleared (Array.Clear) and cloned; then dropped:
// the groups free them, and every node's finalizer runs, as in .NET.
using System;

public sealed class Node
{
    public static int Finalized;
    public object? Arr;
    public int Id;
    ~Node() { Finalized++; }
}

static class Program
{
    static int[] Lengths(int rank)
    {
        var l = new int[rank];
        for (int d = 0; d < rank; d++) l[d] = 1 + (d + 1) % 2;
        return l;
    }

    static int[] Index(int rank, int k, int[] lengths)
    {
        var idx = new int[rank];
        for (int d = rank - 1; d >= 0; d--) { idx[d] = k % lengths[d]; k /= lengths[d]; }
        return idx;
    }

    static int Round(Type t, int rank, int baseId)
    {
        var lengths = Lengths(rank);
        var a = Array.CreateInstance(t, lengths);
        var b = Array.CreateInstance(t, lengths);
        int sum = 0;
        for (int k = 0; k < a.Length; k++)
        {
            var n = new Node { Id = baseId + k, Arr = a };
            a.SetValue(n, Index(rank, k, lengths));
        }
        Array.Copy(a, b, a.Length);
        ((Node)b.GetValue(Index(rank, 0, lengths))!).Arr = b;
        Array.Clear(a, 0, a.Length / 2);
        var c = (Array)b.Clone();
        for (int k = 0; k < c.Length; k++) sum += ((Node?)c.GetValue(Index(rank, k, lengths)))?.Id ?? -1;
        int nulls = 0;
        for (int k = 0; k < a.Length; k++) if (a.GetValue(Index(rank, k, lengths)) == null) nulls++;
        Console.WriteLine(a.GetType() + " rank " + a.Rank + " length " + a.Length + " cleared " + nulls + " sum " + sum + " " + (c.GetType() == b.GetType()));
        return a.Length;
    }

    static void Run(int extra)
    {
        var t = Type.GetType("No" + new string('d', 1 + extra) + "e")!;
        int made = 0, id = 0;
        // (ranks 2, 3 and 5, and one the program computes)
        foreach (int r in new[] { 2, 3, 5, 4 + extra * 3 }) { made += Round(t, r, id); id += 100; }
        Console.WriteLine("made " + made);
    }

    static void Main(string[] args)
    {
        GC.KeepAlive(new Type[] { typeof(Node) });
        Run(args.Length);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("finalized " + Node.Finalized);
    }
}
