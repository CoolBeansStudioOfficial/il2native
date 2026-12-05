// live: 0
// A move under exceptions (the Owned store, docs/design/SHIFT-2.md 2.5): a child taken out of one parent and stored into
// another, with a throw between the take and the store on some rounds (the handler puts it back, or into its own
// descendant: a cycle, or drops it), a finally that reattaches, and a filter that reads the tree. Every node is freed
// (the heap check) and the output, exceptions included, is .NET's.
using System;
using System.Collections.Generic;

sealed class M
{
    public List<M> Kids = new();
    public M? Other;
    public int Id;
}

static class Program
{
    static int s_ids;
    static M Make(int d) { var n = new M { Id = s_ids++ }; if (d > 0) for (int i = 0; i < 2; i++) n.Kids.Add(Make(d - 1)); return n; }
    static long Sum(M n, int budget) { long s = n.Id; if (budget > 0) { foreach (var k in n.Kids) s += 2 * Sum(k, budget - 1); if (n.Other != null) s += Sum(n.Other, budget - 1); } return s; }
    static void Check(int round, M m) { if (round % 3 == 1) throw new InvalidOperationException("round " + round + " at " + m.Id); }

    static void Main()
    {
        long sum = 0;
        for (int round = 0; round < 9; round++)
        {
            var root = Make(3);
            var from = root.Kids[0];
            var moved = from.Kids[1];
            from.Kids.RemoveAt(1);
            try
            {
                Check(round, moved);
                root.Kids[1].Kids.Add(moved);
            }
            catch (InvalidOperationException e) when (Sum(root, 1) > 0)
            {
                Console.WriteLine(e.Message);
                if (round % 2 == 0) from.Kids.Add(moved);
                else moved.Kids[0].Kids.Add(moved);        // into its own descendant: a cycle cut off from root
            }
            finally
            {
                root.Other = round % 4 == 0 ? root.Kids[1] : null;
            }
            sum += Sum(root, 6);
        }
        Console.WriteLine(sum);
    }
}
