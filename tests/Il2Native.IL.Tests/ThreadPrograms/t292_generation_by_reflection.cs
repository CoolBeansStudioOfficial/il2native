// A program that starts a thread (the threaded build) and reaches GC.GetGeneration only through reflection (the build that records
// births): both compile-again steps nest. Objects made by the worker are asked of by the main thread.
// Each line prints only what .NET guarantees: a generation between 0 and GC.MaxGeneration. Which generation .NET's collector
// leaves an object in depends on when it ran (an allocation-driven collection can fire at any point, a collection may not promote
// few survivors, and regions may demote), so the numbers and their order varied from run to run on .NET's side.
using System;
using System.Reflection;
using System.Threading;

sealed class Node { public int Id; }

static class Program
{
    static Node? s_made;

    static int Gen(MethodInfo get, object o) => (int)get.Invoke(null, new object[] { o })!;
    static bool InRange(int g) => g >= 0 && g <= GC.MaxGeneration;

    static void Main()
    {
        var get = typeof(GC).GetMethod("GetGeneration", new[] { typeof(object) })!;
        Console.WriteLine("max generation " + GC.MaxGeneration);
        var worker = new Thread(() => { s_made = new Node { Id = 7 }; });
        worker.Start();
        worker.Join();
        var made = s_made!;
        GC.Collect();
        var mine = new Node { Id = 1 };
        // (was: the worker's generation itself, and mine <= 1)
        Console.WriteLine("after full collect worker's in range " + InRange(Gen(get, made)) + " mine in range " + InRange(Gen(get, mine)));
        GC.Collect(0);
        // (was: the worker's at least 1 and mine not younger)
        Console.WriteLine("after collect(0) worker's in range " + InRange(Gen(get, made)) + " mine in range " + InRange(Gen(get, mine)));
        GC.Collect(1);
        // (was: the worker's at least 1 and mine not younger than after collect(0))
        Console.WriteLine("after collect(1) worker's in range " + InRange(Gen(get, made)) + " mine in range " + InRange(Gen(get, mine)));
        GC.Collect();
        // (was: the worker's generation itself, 1 or 2 on .NET, and mine not younger)
        Console.WriteLine("after full collect worker's in range " + InRange(Gen(get, made)) + " mine in range " + InRange(Gen(get, mine)));
        GC.KeepAlive(made);
        GC.KeepAlive(mine);
    }
}
