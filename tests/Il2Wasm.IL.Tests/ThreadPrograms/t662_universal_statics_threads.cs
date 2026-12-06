// The statics of made universal instances under threads: Counter<Point> and Counter<long> made at run time each have their
// own static fields (made at the first access, by whichever thread comes first), updated under a lock by four threads.
using System;
using System.Threading;

public struct Point { public int X, Y; }
public sealed class Counter<T>
{
    public static T Last = default!;
    public static int Count;
    static readonly object s_gate = new object();
    public void Note(T v) { lock (s_gate) { Last = v; Count++; } }
    public override string ToString() => typeof(T).Name + " " + Count + " " + (Last is null ? "null" : "set");
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Point), typeof(long) });
        var cp = typeof(Counter<>).MakeGenericType(Type.GetType(Name("Point"))!);
        var cl = typeof(Counter<>).MakeGenericType(Type.GetType(Name("System.Int64"))!);
        var notep = cp.GetMethod("Note")!; var notel = cl.GetMethod("Note")!;
        var threads = new Thread[4];
        for (int t = 0; t < 4; t++)
        {
            int me = t;
            threads[t] = new Thread(() =>
            {
                var a = Activator.CreateInstance(cp)!; var b = Activator.CreateInstance(cl)!;
                for (int r = 0; r < 100; r++)
                {
                    notep.Invoke(a, new object[] { new Point { X = me, Y = r } });
                    notel.Invoke(b, new object[] { (long)me * r });
                }
            });
            threads[t].Start();
        }
        foreach (var th in threads) th.Join();
        Console.WriteLine(Activator.CreateInstance(cp)!.ToString());
        Console.WriteLine(Activator.CreateInstance(cl)!.ToString());
        Console.WriteLine(cp.GetField("Count")!.GetValue(null) + " " + cl.GetField("Count")!.GetValue(null));
    }
}
