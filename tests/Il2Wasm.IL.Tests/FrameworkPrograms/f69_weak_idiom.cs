// The weak-target idiom (docs/IDIOMS.md): a fresh object whose last strong use is the weak-handle constructor lives,
// under a collector, until the next collection, and code reads it back. System.Xml.Linq's XNamespace.EnsureNamespace
// is the shape (here in plain C#, with a cap on the loop so a build without the rule prints "spun" instead of
// hanging); the loop whose body has no read; the exception path; and the library itself, `XName n = "a"`.
using System;
using System.Linq;
using System.Threading;
using System.Xml.Linq;

sealed class Ns
{
    public readonly string Name;
    public Ns(string name) { Name = name; }
    static WeakReference<Ns>? s_none;
    public static Ns None => Ensure(ref s_none, "");

    // (the shape: read the target; when it is gone, make a new object and a weak reference to it, and go round)
    static Ns Ensure(ref WeakReference<Ns>? r, string name)
    {
        int rounds = 0;
        while (true)
        {
            var old = r;
            if (old != null && old.TryGetTarget(out Ns? ns)) return ns;
            if (++rounds > 100) { Console.WriteLine("spun"); return new Ns(name); }
            Interlocked.CompareExchange(ref r, new WeakReference<Ns>(new Ns(name)), old);
        }
    }
}

sealed class Counted
{
    public static int Died;
    ~Counted() { Died++; }
}

static class Program
{
    static void NoReadLoop(int n)
    {
        WeakReference? w = null;
        for (int i = 0; i < n; i++)
        {
            w = new WeakReference(new Counted());
            if (i == n / 2)
            {
                GC.Collect(); GC.WaitForPendingFinalizers();
                // (the objects of the iterations before this one are gone, at most the current one is held)
                Console.WriteLine("half: " + (Counted.Died >= n / 2 - 1 && Counted.Died <= n / 2 + 1));
            }
        }
        GC.KeepAlive(w);
    }

    static void Throws()
    {
        var w = new WeakReference<Counted>(new Counted());
        throw new InvalidOperationException("after the weak reference");
    }

    static int Main()
    {
        var a = Ns.None;
        var b = Ns.None;
        Console.WriteLine(a.Name.Length + " " + b.Name.Length);

        NoReadLoop(400);
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine("died: " + Counted.Died);

        int before = Counted.Died;
        try { Throws(); } catch (InvalidOperationException e) { Console.WriteLine(e.Message); }
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine("after throw: " + (Counted.Died - before));

        XName n = "a";
        Console.WriteLine(n.LocalName + " [" + n.NamespaceName + "]");
        XNamespace ns = "urn:x";
        Console.WriteLine((ns + "b").ToString());
        var e1 = new XElement("a", new XAttribute("b", "c"), new XElement(ns + "d"));
        Console.WriteLine(e1.ToString());
        var doc = XDocument.Parse("<?xml version=\"1.0\"?><r xmlns:p=\"urn:p\"><p:q k=\"v\"/></r>");
        foreach (var el in doc.Root!.Descendants()) Console.WriteLine(el.Name + " " + el.Attributes().Count());
        return 0;
    }
}
