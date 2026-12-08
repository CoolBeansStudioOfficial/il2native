// live: 0
// Made md arrays of collapsed ranks without cycles (lead 2026-12-06 203901): references counted through Clone (a whole object's copy), Array.Copy
// within one array both ways (overlapping ranges), Array.Clear of a middle range, Array.Copy between two arrays of the rank, and the reverse; each
// element's finalizer runs once the arrays go, and every count is right at exit.
using System;

public sealed class Leaf
{
    public static int Finalized;
    public int Id;
    ~Leaf() { Finalized++; }
    public override string ToString() => "L" + Id;
}

static class Program
{
    static string Row(Array a)
    {
        var s = "";
        var idx = new int[a.Rank];
        for (int k = 0; k < a.Length; k++)
        {
            int rest = k;
            for (int d = a.Rank - 1; d >= 0; d--) { idx[d] = rest % a.GetLength(d); rest /= a.GetLength(d); }
            s += (a.GetValue(idx)?.ToString() ?? "-") + " ";
        }
        return s.TrimEnd();
    }

    static void Work(Type t, int[] lengths)
    {
        var a = Array.CreateInstance(t, lengths);
        var idx = new int[lengths.Length];
        for (int k = 0; k < a.Length; k++)
        {
            int rest = k;
            for (int d = lengths.Length - 1; d >= 0; d--) { idx[d] = rest % lengths[d]; rest /= lengths[d]; }
            a.SetValue(new Leaf { Id = k }, idx);
        }
        var c = (Array)a.Clone();
        Array.Copy(a, 0, a, 2, a.Length - 2);
        Console.WriteLine(a.GetType() + ": " + Row(a));
        Array.Copy(a, 3, a, 1, a.Length - 3);
        Console.WriteLine("left:   " + Row(a));
        Array.Clear(a, 2, 3);
        Console.WriteLine("clear:  " + Row(a));
        var b = Array.CreateInstance(t, lengths);
        Array.Copy(c, 1, b, 0, c.Length - 1);
        Array.Copy(b, a, b.Length);
        Console.WriteLine("copied: " + Row(a) + " | clone " + Row(c));
    }

    static void Main(string[] args)
    {
        GC.KeepAlive(new Type[] { typeof(Leaf) });
        var t = Type.GetType("Le" + "af".Substring(args.Length))!;
        Work(t, new[] { 2, 4 });
        Work(t, new[] { 2, 2, 2 });
        Work(t, new[] { 1, 2, 1, 2, 2 });
        int r = 6 + args.Length;
        var l = new int[r];
        for (int d = 0; d < r; d++) l[d] = d < 3 ? 2 : 1;
        Work(t, l);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("finalized " + Leaf.Finalized);
    }
}
