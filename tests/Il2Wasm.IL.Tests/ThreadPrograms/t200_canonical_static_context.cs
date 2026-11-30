// live: 0
// The context a static method of shared canonical code runs for (the global __canon_ctx, a thread's own) with two threads on different made instances:
// each instance's static counter counts its own thread's calls.
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Counter<T> where T : class
{
    static int s_made = typeof(T).Name.Length * 1000;
    public static int Next() => Interlocked.Increment(ref s_made);
    public int Bump() => Next();
    public string Who() => typeof(T).Name + " " + s_made;
}
sealed class Apple { }
sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        var objs = new List<object>();
        foreach (var name in new[] { "Apple", "Pear" })
        {
            var o = Activator.CreateInstance(typeof(Counter<>).MakeGenericType(Type.GetType(name)!))!;
            o.GetType().GetMethod("Bump")!.Invoke(o, null); // (the statics of each are made before the threads start)
            objs.Add(o);
        }
        var threads = new List<Thread>();
        foreach (var o in objs)
        {
            var bump = o.GetType().GetMethod("Bump")!;
            var t = new Thread(() => { for (int k = 0; k < 500; k++) bump.Invoke(o, null); });
            threads.Add(t);
            t.Start();
        }
        foreach (var t in threads) t.Join();
        foreach (var o in objs) Console.WriteLine(o.GetType().GetMethod("Who")!.Invoke(o, null));
    }
}
