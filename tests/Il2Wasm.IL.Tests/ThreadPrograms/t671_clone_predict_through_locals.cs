// S3 piece tokens, the prediction: the root's flow to the address goes through a local, a phi (two branches store it) and
// Array.Copy in a helper that calls itself (the parameter's memo while it recurses). The audit would turn the clone off
// (the array model reads the elements by type); the prediction does it before the solve. Behaviour is .NET's.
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

    static Item[] Grow(Item[] a, int times)
    {
        if (times == 0) return a;
        var b = new Item[a.Length * 2];
        Array.Copy(a, b, a.Length);
        for (int i = a.Length; i < b.Length; i++) b[i] = new Item(i);
        return Grow(b, times - 1);
    }

    static void Main()
    {
        long total = 0;
        var t = new Thread(() =>
        {
            Item[] mine;
            if (Environment.ProcessorCount > 0) mine = Make(3, 7); else mine = Make(4, 9);
            var held = mine;
            var big = Grow(held, 3);
            foreach (var x in big) total += x.V;
            total += mine.Length;
        });
        t.Start();
        t.Join();
        Console.WriteLine(total);
    }
}
