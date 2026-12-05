// live: 0
// A graph that really is cyclic (the Owned store's negative, docs/design/SHIFT-2.md 2.5): vertices with a List of
// out-edges and an array of neighbours, edges added between random vertices (self loops, back edges, two-cycles),
// vertices detached and reconnected, and the graph let go through its last outside reference. Nothing here is a
// tree; every vertex is freed (the heap check), and the output is .NET's.
using System;
using System.Collections.Generic;

sealed class V
{
    public List<V> Out = new();
    public V?[] Near = new V?[2];
    public int Id;
}

static class Program
{
    static uint s_seed = 11;
    static int R(int n) { s_seed = s_seed * 1664525u + 1013904223u; return (int)((s_seed >> 8) % (uint)n); }

    static long Reach(V start)
    {
        var seen = new HashSet<int>();
        var stack = new Stack<V>();
        stack.Push(start);
        long s = 0;
        while (stack.Count > 0)
        {
            var v = stack.Pop();
            if (!seen.Add(v.Id)) continue;
            s += v.Id;
            foreach (var w in v.Out) stack.Push(w);
            foreach (var w in v.Near) if (w != null) stack.Push(w);
        }
        return s * 1000 + seen.Count;
    }

    static void Main()
    {
        long sum = 0;
        for (int round = 0; round < 4; round++)
        {
            var vs = new V[24];
            for (int i = 0; i < vs.Length; i++) vs[i] = new V { Id = i + round * 100 };
            for (int e = 0; e < 60; e++) vs[R(24)].Out.Add(vs[R(24)]);
            for (int i = 0; i < vs.Length; i++) { vs[i].Near[0] = vs[(i + 1) % vs.Length]; vs[i].Near[1] = vs[i]; }
            var cut = vs[5];
            cut.Out.Clear();
            vs[7].Out.Add(cut);
            cut.Out.Add(vs[7]);
            sum += Reach(vs[0]) + Reach(cut);
            var keep = vs[R(24)];
            vs = null!;
            sum += Reach(keep);
        }
        Console.WriteLine(sum);
    }
}
