// A program that starts a thread (the threaded build) and reaches GC.GetGeneration only through reflection (the build that records
// births): both compile-again steps nest, and the generations are .NET's. Objects made by the worker are asked of by the main thread.
using System;
using System.Reflection;
using System.Threading;

sealed class Node { public int Id; }

static class Program
{
    static Node? s_made;

    static void Main()
    {
        var get = typeof(GC).GetMethod("GetGeneration", new[] { typeof(object) })!;
        var worker = new Thread(() => { s_made = new Node { Id = 7 }; });
        worker.Start();
        worker.Join();
        var made = s_made!;
        GC.Collect();
        var mine = new Node { Id = 1 };
        Console.WriteLine("worker's " + get.Invoke(null, new object[] { made }) + " mine " + get.Invoke(null, new object[] { mine }));
        GC.Collect(0);
        Console.WriteLine("worker's " + get.Invoke(null, new object[] { made }) + " mine " + get.Invoke(null, new object[] { mine }));
        GC.Collect(1);
        Console.WriteLine("worker's " + get.Invoke(null, new object[] { made }) + " mine " + get.Invoke(null, new object[] { mine }));
        GC.KeepAlive(made);
        GC.KeepAlive(mine);
    }
}
