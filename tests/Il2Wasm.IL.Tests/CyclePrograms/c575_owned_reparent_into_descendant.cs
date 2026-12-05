// live: 0
// A reparent into a descendant (the Owned store's negative, docs/design/SHIFT-2.md 2.5): a node taken out of its
// parent's list and added to the list of one of its own descendants. That closes a cycle cut off from the root, which
// no depth or detached-root proof may take as acyclic: it must stay in a group and be freed with it when the cut-off
// cycle is let go (the heap check). Children arrays and a List both; the output is .NET's.
using System;
using System.Collections.Generic;

sealed class LNode
{
    public List<LNode> Kids = new();
    public int Id;
}

sealed class ANode
{
    public ANode?[] Kids = new ANode?[2];
    public int Id;
}

static class Program
{
    static int s_ids;
    static LNode MakeL(int d) { var n = new LNode { Id = s_ids++ }; if (d > 0) { n.Kids.Add(MakeL(d - 1)); n.Kids.Add(MakeL(d - 1)); } return n; }
    static ANode MakeA(int d) { var n = new ANode { Id = s_ids++ }; if (d > 0) { n.Kids[0] = MakeA(d - 1); n.Kids[1] = MakeA(d - 1); } return n; }
    static long SumL(LNode n, int budget) { long s = n.Id; if (budget > 0) foreach (var k in n.Kids) s += SumL(k, budget - 1); return s; }
    static long SumA(ANode? n, int budget) => n == null || budget < 0 ? 0 : n.Id + SumA(n.Kids[0], budget - 1) + SumA(n.Kids[1], budget - 1);

    static void Main()
    {
        long sum = 0;
        for (int round = 0; round < 6; round++)
        {
            var root = MakeL(4);
            var x = root.Kids[round & 1];
            root.Kids.RemoveAt(round & 1);
            var below = x.Kids[0].Kids[1];
            below.Kids.Add(x);                 // x is now below itself: a cycle cut off from root
            sum += SumL(root, 6) + SumL(below, 6);

            var ar = MakeA(4);
            var y = ar.Kids[1]!;
            ar.Kids[1] = null;
            var deep = y.Kids[0]!.Kids[0]!;
            deep.Kids[1] = y;                  // the same with element stores
            sum += SumA(ar, 6) + SumA(deep, 6);
        }
        Console.WriteLine(sum);
    }
}
