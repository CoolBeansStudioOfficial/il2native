// live: 0
// The context a static method of shared canonical code runs for (the global __canon_ctx, a thread's own), and the one-time initialization of a made
// instance's statics, with four threads: two on each of two made instances, each instance's statics first reached inside the threads (the static
// initializer must run once per instance: the seed is added once).
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Counter<T> where T : class
{
    static int s_made = Seed();
    static int Seed() { Thread.Sleep(5); return typeof(T).Name.Length * 1000; }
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
            objs.Add(Activator.CreateInstance(typeof(Counter<>).MakeGenericType(Type.GetType(name)!))!);
        var threads = new List<Thread>();
        foreach (var o in new[] { objs[0], objs[1], objs[0], objs[1] })
        {
            var bump = o.GetType().GetMethod("Bump")!;
            var f = (Func<int>)bump.CreateDelegate(typeof(Func<int>), o); // (a delegate to the made instance's method: reflection's own first calls are not the subject here)
            var t = new Thread(() => { for (int k = 0; k < 500; k++) f(); });
            threads.Add(t);
            t.Start();
        }
        foreach (var t in threads) t.Join();
        foreach (var o in objs) Console.WriteLine(o.GetType().GetMethod("Who")!.Invoke(o, null));
    }
}
