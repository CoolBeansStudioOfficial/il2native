// Exact instances share code (docs/design/SHIFT-4.md 2.4, piece D): seven reference instantiations of the collections, sorting and LINQ
// (the probe p3 of the design) print what .NET prints with their bodies shared: ShareConstants groups the instances of one generic
// definition (WasmFunction.Family), whose inlined siblings now carry one inline scope per frame name.
using System;
using System.Collections.Generic;
using System.Linq;
public sealed class A { public int V; } public sealed class B { public int V; } public sealed class C { public int V; } public sealed class D { public int V; }
public sealed class E { public int V; } public sealed class F { public int V; }
static class Program
{
    static int Use<T>(Func<int, T> mk, Func<T, int> get)
    {
        var l = new List<T>(); for (int i = 0; i < 10; i++) l.Add(mk(i));
        var d = new Dictionary<string, T>(); foreach (var x in l) d[get(x).ToString()] = x;
        var q = new Queue<T>(l); var s = new HashSet<T>(l);
        l.Sort((x, y) => get(y) - get(x)); l.Reverse(); l.RemoveAt(0); l.Insert(0, mk(99));
        return l.Where(x => get(x) > 3).Select(get).Sum() + d.Count + q.Count + s.Count + l.IndexOf(l[2]) + (l.Contains(l[1]) ? 1 : 0) + l.ToArray().Length;
    }
    static void Main()
    {
        int t = 0;
        t += Use(i => new A { V = i }, x => x.V); t += Use(i => new B { V = i }, x => x.V); t += Use(i => new C { V = i }, x => x.V);
        t += Use(i => new D { V = i }, x => x.V); t += Use(i => new E { V = i }, x => x.V); t += Use(i => new F { V = i }, x => x.V);
        t += Use(i => "s" + i, x => x.Length);
        Console.WriteLine(t);
    }
}
