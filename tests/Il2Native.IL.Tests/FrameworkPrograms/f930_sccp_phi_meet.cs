// Constant propagation (Reach/Sccp.cs): a value that joins at a merge is a constant only when every edge that can run
// brings the same constant; a branch on a value only the run knows keeps both edges, so the join is not one constant and
// nothing folds. Edges that cannot run (a constant condition) are left out of the join, which then folds.
// IL2NATIVE_SCCP_PHI_BREAK=1 (the rule broken: the first edge's value is the join's) folds each join to one side's
// constant, the runtime's own joins among them: the module no longer runs as .NET does.
using System;

static class P
{
    static readonly int[] s_bits = [0, 1, 1, 0];

    static int Pick(int bit)
    {
        int x = 1;
        if (bit != 0) x = 2;
        return x;
    }

    static int Loop(int n)
    {
        int acc = 0, step = 3;
        for (int i = 0; i < n; i++) { acc += step; step = 5; }
        return acc;
    }

    static string Text(int bit)
    {
        string s = "zero";
        if (bit == 1) s = "one";
        return s;
    }

    static int Folds()
    {
        // (a constant condition: only one edge runs, the join is that constant)
        int y = 7;
        if (s_bits.Length < 0) y = 9;
        return y;
    }

    static void Main(string[] args)
    {
        var picks = new int[s_bits.Length];
        for (int i = 0; i < s_bits.Length; i++) picks[i] = Pick(s_bits[i] + args.Length);
        Console.WriteLine("pick " + string.Join(",", picks));
        Console.WriteLine("loop " + Loop(s_bits.Length + args.Length) + " " + Loop(1 + args.Length));
        Console.WriteLine("text " + Text(s_bits[1]) + " " + Text(s_bits[0]));
        Console.WriteLine("folds " + Folds());
    }
}
