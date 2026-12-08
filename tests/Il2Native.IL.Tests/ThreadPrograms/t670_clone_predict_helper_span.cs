// S3 piece tokens, the prediction (CloneTokens.PredictOffs): the worker's array from Make reaches an element's address only
// through a helper's parameter (Fill takes it as a Span, whose op_Implicit makes the address). The clone is turned off before
// the first token solve, as the audit would after it; the other worker's array, which reaches no address, keeps its clone.
// Behaviour is .NET's either way.
// escape: shared Item
using System;
using System.Threading;

sealed class Item
{
    public int V;
    public Item(int v) { V = v; }
}

static class Program
{
    static Item[] Make(int n, int b)
    {
        var a = new Item[n];
        for (int i = 0; i < n; i++) a[i] = new Item(b + i);
        return a;
    }

    static void Fill(Span<Item> s, Item x) { for (int i = 0; i < s.Length; i += 2) s[i] = x; }

    static int Sum(Item[] a) { int t = 0; foreach (var x in a) t += x.V; return t; }

    static readonly Item s_shared = new Item(100);

    static void Main()
    {
        int r1 = 0, r2 = 0;
        var t1 = new Thread(() => { var mine = Make(5, 1); Fill(mine, s_shared); r1 = Sum(mine); });
        var t2 = new Thread(() => { var mine = Make(5, 10); r2 = Sum(mine); });
        t1.Start(); t2.Start();
        t1.Join(); t2.Join();
        Console.WriteLine(r1 + " " + r2 + " " + s_shared.V);
    }
}
