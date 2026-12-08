// live: 0
// Parameter-store summaries for methods that are not constructors (docs/design/SHIFT-5.md 2.3): an Init method and a property setter of
// a base class, called on objects of three subclasses with different arguments, and the same field also stored by plain code (not a
// parameter store) in one subclass. Each holder type's key holds what its own calls gave it; what reads the field back is what .NET
// reads, and every object is freed when let go, cycles among them included.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

abstract class Part : Tracked
{
    public object Payload;
    public Part Owner { get; set; }
    public Part Init(object payload, Part owner) { Payload = payload; Owner = owner; return this; }
}

sealed class Leaf : Part { }
sealed class Branch : Part { public List<Part> Kids = new(); public void Adopt(Part p) { Kids.Add(p); p.Owner = this; } }
sealed class Shadow : Part { public void Mirror(Part p) { Payload = p.Payload; Owner = p; } }

static class P
{
    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    static string Build(int n)
    {
        var root = (Branch)new Branch().Init("root" + n, null);
        for (int i = 0; i < 6; i++)
        {
            var b = (Branch)new Branch().Init(i, root);
            root.Adopt(b);
            for (int j = 0; j < 3; j++) b.Adopt(new Leaf().Init(new[] { i, j }, null));
            var s = new Shadow();
            s.Mirror(b.Kids[0]);
            b.Adopt(s);
        }
        root.Payload = root;   // (a plain store of the holder itself)
        var parts = new System.Text.StringBuilder();
        foreach (var k in root.Kids)
            if (k is Branch b)
                foreach (var x in b.Kids)
                    parts.Append(x.GetType().Name[0]).Append(x.Payload is int[] a ? a[1].ToString() : x.Payload?.GetType().Name ?? "-").Append(x.Owner == b ? "" : "!").Append(' ');
        return (root.Payload == root) + " " + parts.ToString().TrimEnd();
    }

    static void Main()
    {
        for (int n = 0; n < 3; n++)
        {
            Console.WriteLine(Build(n));
            Collect();
            Console.WriteLine("live " + Tracked.Live);
        }
    }
}
