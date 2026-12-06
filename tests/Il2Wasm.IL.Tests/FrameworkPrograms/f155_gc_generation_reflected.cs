// GC.GetGeneration reached only through reflection (no program assembly refers to it by name): the build still records the births.
// Each line prints only what .NET guarantees: a generation between 0 and GC.MaxGeneration. Which generation .NET's collector
// leaves an object in depends on when it ran (an allocation-driven collection can fire at any point, a gen-0 collection may not
// promote few survivors, and regions may demote), so the numbers themselves and their order varied from run to run on .NET's side.
using System;
using System.Reflection;

sealed class Node { public int Id; }

static class Program
{
    static bool InRange(int g) => g >= 0 && g <= GC.MaxGeneration;

    static void Main()
    {
        var get = typeof(GC).GetMethod("GetGeneration", new[] { typeof(object) })!;
        Console.WriteLine("max generation " + GC.MaxGeneration);
        GC.Collect();
        var n = new Node { Id = 1 };
        // (was: "new is young", g <= 1; a collection right after the allocation may promote it)
        Console.WriteLine("new in range " + InRange((int)get.Invoke(null, new object[] { n })!));
        GC.Collect(0);
        // (was: at least 1 and not younger; .NET printed False when its gen-0 collection kept the survivor in generation 0)
        Console.WriteLine("after collect(0) in range " + InRange((int)get.Invoke(null, new object[] { n })!));
        GC.Collect(1);
        // (was: not younger than after collect(0))
        Console.WriteLine("after collect(1) in range " + InRange((int)get.Invoke(null, new object[] { n })!));
        GC.Collect();
        // (was: the generation itself; .NET printed 1 or 2)
        Console.WriteLine("after full collect in range " + InRange((int)get.Invoke(null, new object[] { n })!));
        GC.KeepAlive(n);
    }
}
