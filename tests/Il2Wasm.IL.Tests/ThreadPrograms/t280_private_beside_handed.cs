// live: 1
// (what its statics and its lambdas' cache keep: the rest is freed)
// What the thread escape analysis (docs/MEMORY-IR.md 6.2, 6.5, 6.6) proves local beside what a thread is handed, and that the
// work on the local part (counts, a list and its enumerator, Interlocked and lock on a private object, Array.Copy, SetValue
// and GetValue between arrays of different element types, a private box) gives .NET's answers while another thread runs.
// escape: shared Handed
// escape: local Private, PrivateNode, Counter
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

class Handed { public int V; public string Tag = "handed"; }
class PrivateNode { public int N; public PrivateNode? Next; public string Name = "n"; }
class Private { public int V; public readonly List<PrivateNode> Nodes = new(); public object Gate = new object(); }
class Counter { public int Count; public long Big; }

static class P
{
    static void Main()
    {
        var h = new Handed();
        var done = new ManualResetEventSlim();
        var worker = new Thread(() => { h.V = 41; done.Set(); });
        worker.Start();

        // private work while the worker runs
        var p = new Private();
        var c = new Counter();
        for (int i = 0; i < 2000; i++)
        {
            var n = new PrivateNode { N = i, Name = "node" + (i % 7) };
            if (p.Nodes.Count > 0) n.Next = p.Nodes[p.Nodes.Count - 1];
            p.Nodes.Add(n);
            Interlocked.Increment(ref p.V);
            Interlocked.Add(ref c.Count, 2);
            Interlocked.Exchange(ref c.Count, Interlocked.CompareExchange(ref c.Count, 5, 4000) + 1);
            lock (p.Gate) { c.Big += i; }
        }
        long sum = 0;
        foreach (var n in p.Nodes) sum += n.N;
        Console.WriteLine($"{p.V} {c.Count} {c.Big} {sum} {p.Nodes.Count} {p.Nodes[1999].Next!.N}");

        // arrays of different element types: the copies that are not a plain move
        object[] objs = new object[4];
        string[] strs = { "a", "b", "c", "d" };
        Array.Copy(strs, objs, 4);
        Console.WriteLine(string.Join(",", objs.Select(o => o.ToString())));
        object[] more = new object[4];
        Array.Copy(objs, 1, more, 0, 3);
        more.SetValue("z", 3);
        Console.WriteLine(string.Join(",", more.Select(o => o?.ToString() ?? "-")));
        Array ints = new int[3];
        ints.SetValue(7, 1);
        Console.WriteLine(ints.GetValue(1) + " " + ints.GetValue(0));
        var nodes = new PrivateNode[3];
        Array.Copy(p.Nodes.ToArray(), 5, nodes, 0, 3);
        Console.WriteLine(string.Join(",", nodes.Select(n => n.N)));
        try { objs.SetValue(5, 0); Console.WriteLine("set"); strs.SetValue(5, 0); } catch (InvalidCastException) { Console.WriteLine("cast"); }

        done.Wait();
        worker.Join();
        Console.WriteLine(h.V + 1 + h.Tag);
    }
}
