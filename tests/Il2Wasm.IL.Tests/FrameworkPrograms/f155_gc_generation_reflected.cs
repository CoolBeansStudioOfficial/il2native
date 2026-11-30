// GC.GetGeneration reached only through reflection (no program assembly refers to it by name): the build still records the births.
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
        Console.WriteLine("new " + get.Invoke(null, new object[] { n }));
        GC.Collect(0);
        Console.WriteLine("after collect(0) " + get.Invoke(null, new object[] { n }));
        GC.Collect(1);
        Console.WriteLine("after collect(1) " + get.Invoke(null, new object[] { n }));
        GC.KeepAlive(n);
    }
}
