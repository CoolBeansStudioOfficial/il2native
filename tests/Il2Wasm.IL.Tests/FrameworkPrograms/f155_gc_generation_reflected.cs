// GC.GetGeneration reached only through reflection (no program assembly refers to it by name): the build still records the births.
// Only relations that hold whenever an allocation-driven collection happens to fire are printed.
using System;
using System.Reflection;

sealed class Node { public int Id; }

static class Program
{
    static void Main()
    {
        var get = typeof(GC).GetMethod("GetGeneration", new[] { typeof(object) })!;
        GC.Collect();
        var n = new Node { Id = 1 };
        int g0 = (int)get.Invoke(null, new object[] { n })!;
        Console.WriteLine("new is young " + (g0 <= 1));
        GC.Collect(0);
        int g1 = (int)get.Invoke(null, new object[] { n })!;
        Console.WriteLine("after collect(0) at least 1 " + (g1 >= 1 && g1 >= g0));
        GC.Collect(1);
        int g2 = (int)get.Invoke(null, new object[] { n })!;
        Console.WriteLine("after collect(1) at least 1 " + (g2 >= g1));
        GC.Collect();
        Console.WriteLine("after full collect " + get.Invoke(null, new object[] { n }));
        GC.KeepAlive(n);
    }
}
