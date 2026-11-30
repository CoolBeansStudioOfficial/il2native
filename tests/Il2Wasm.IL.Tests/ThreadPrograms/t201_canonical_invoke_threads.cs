// live: 0
// MethodInfo.Invoke from two threads on one made instance, its statics first reached inside the threads: every Interlocked increment of the instance's static counts (the
// thread analysis keeps the statics of shared canonical code shared: a plain add in the shared Interlocked.Increment lost increments).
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
    static int s_total; static readonly HashSet<int> s_seen = new();
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        var objs = new List<object>();
        foreach (var name in new[] { "Apple" })
            objs.Add(Activator.CreateInstance(typeof(Counter<>).MakeGenericType(Type.GetType(name)!))!);
        var threads = new List<Thread>();
        foreach (var o in new[] { objs[0], objs[0] })
        {
            var bump = o.GetType().GetMethod("Bump")!;
            
            var t = new Thread(() => { int n = 0; try { for (int k = 0; k < 500; k++) { var r = (int)bump.Invoke(o, null)!; n++; lock (s_seen) { if (!s_seen.Add(r)) Console.WriteLine("DUP " + r); } } } catch (Exception e) { Console.WriteLine("EX " + e.GetType().Name + " " + e.Message + " after " + n); } Interlocked.Add(ref s_total, n); });
            threads.Add(t);
            t.Start();
        }
        foreach (var t in threads) t.Join();
        Console.WriteLine("total " + s_total + " distinct " + s_seen.Count + " min " + System.Linq.Enumerable.Min(s_seen) + " max " + System.Linq.Enumerable.Max(s_seen)); foreach (var o in objs) Console.WriteLine(o.GetType().GetMethod("Who")!.Invoke(o, null));
    }
}
