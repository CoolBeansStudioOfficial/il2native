// Universal shared code under threads (docs/design/SHIFT-4.md 2.2): four threads call made Holder<Point> and Holder<int>
// instances through IGet<T> (the int calls through adapters), alternating between the two so each thread's context cache
// (a per-thread global) misses and refills, every value and reference count kept per instance.
using System;
using System.Threading;

public struct Point { public int X, Y; public string? Tag; }
public interface IGet<T> { T Get(); void Put(T v); }
public sealed class Holder<T> : IGet<T>
{
    public T Value = default!;
    public T Get() => Value;
    public void Put(T v) { Value = v; }
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Point), typeof(int) });
        var hp = typeof(Holder<>).MakeGenericType(Type.GetType(Name("Point"))!);
        var hi = typeof(Holder<>).MakeGenericType(Type.GetType(Name("System.Int32"))!);
        var results = new string[4];
        var threads = new Thread[4];
        for (int t = 0; t < 4; t++)
        {
            int me = t;
            threads[t] = new Thread(() =>
            {
                var p = (IGet<Point>)Activator.CreateInstance(hp)!;
                var n = (IGet<int>)Activator.CreateInstance(hi)!;
                long sum = 0; int tags = 0;
                for (int r = 0; r < 2000; r++)
                {
                    p.Put(new Point { X = r, Y = me, Tag = r % 100 == 0 ? Name("t" + me) : null });
                    n.Put(n.Get() + r);
                    var q = p.Get();
                    sum += q.X + q.Y;
                    if (q.Tag != null) tags++;
                }
                results[me] = sum + " " + n.Get() + " " + tags + " " + p.Get().Y;
            });
            threads[t].Start();
        }
        foreach (var th in threads) th.Join();
        foreach (var r in results) Console.WriteLine(r);
    }
}
