// One made universal instance shared by threads: a Holder<Point> whose struct field (with a counted string) is replaced
// under a lock by four threads and read by them, so the descriptor-driven store and load of the threaded build run against
// each other; the reference counts of the strings stay exact (every string ends up freed or held).
using System;
using System.Threading;

public struct Point { public int X, Y; public string? Tag; }
public sealed class Holder<T>
{
    public T Value = default!;
    public readonly object Gate = new object();
    public void Put(T v) { lock (Gate) Value = v; }
    public T Get() { lock (Gate) return Value; }
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Point) });
        var closed = typeof(Holder<>).MakeGenericType(Type.GetType(Name("Point"))!);
        var shared = Activator.CreateInstance(closed)!;
        var put = closed.GetMethod("Put")!; var get = closed.GetMethod("Get")!;
        var counts = new int[4];
        var threads = new Thread[4];
        for (int t = 0; t < 4; t++)
        {
            int me = t;
            threads[t] = new Thread(() =>
            {
                int good = 0;
                for (int r = 0; r < 300; r++)
                {
                    put.Invoke(shared, new object[] { new Point { X = me, Y = me * 2, Tag = Name("p" + me) } });
                    var q = (Point)get.Invoke(shared, null)!;
                    if (q.Y == q.X * 2 && q.Tag == "p" + q.X) good++;
                }
                counts[me] = good;
            });
            threads[t].Start();
        }
        foreach (var th in threads) th.Join();
        foreach (var c in counts) Console.WriteLine(c);
        var last = (Point)get.Invoke(shared, null)!;
        Console.WriteLine(last.Y == last.X * 2 && last.Tag == "p" + last.X);
    }
}
