// Constant propagation (Reach/Sccp.cs): an integer reaching a block through a conditional branch on it is narrowed by
// the branch's condition on that edge, the condition as taken on the taken edge and its negation on the other one
// (`if (n < 0) ...; return n > 3 ...`: n is 0 or more after it).
// IL2NATIVE_BRANCH_REFINE_BREAK=1 (the rule broken: the edge not taken is narrowed as if the condition held) decides the
// comparisons after the branch from the wrong range: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

static class P
{
    static readonly int[] s_vals = [-9, -2, 0, 2, 7];

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Sign(int n)
    {
        if (n < 0) return n < -5 ? 1 : 2;
        // (n is 0 or more here: n < 0 below folds to false by the rule)
        return n > 3 ? 3 : n < 0 ? 99 : 4;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Band(long v)
    {
        if (v >= 10) return v > 100 ? "huge" : "big";
        return v <= 9 ? (v > 4 ? "mid" : "low") : "never";
    }

    static void Main(string[] args)
    {
        var outs = new int[s_vals.Length];
        for (int i = 0; i < s_vals.Length; i++) outs[i] = Sign(s_vals[i] + args.Length);
        Console.WriteLine("sign " + string.Join(",", outs));
        Console.WriteLine("band " + Band(3 + args.Length) + " " + Band(7 + args.Length) + " " + Band(50 + args.Length) + " " + Band(500 + args.Length));
    }
}
