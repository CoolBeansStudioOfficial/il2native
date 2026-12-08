// The side table of made value arrays (shift 4 piece C step 2; lead 2026-12-06 215441): an empty array, one element, a large array (20,000
// elements of 12 bytes); hundreds of arrays alive at once over several element types (the table grows), freed in an order unlike their
// making (entries removed from the middle of runs); then each freed array's space taken again by an array of another element type, whose
// GetType() and elements are its own; growth by doubling through `new T[n]` in universal code; a clone of a clone.
using System;

public struct Small { public byte B; public override string ToString() => "s" + B; }
public struct Mid { public long A; public int B; public override string ToString() => A + "/" + B; }
public struct Big { public decimal M; public Guid G; public string? S; public override string ToString() => M + ":" + (S ?? "-"); }

public interface IGrow { void Push(object o); int Capacity { get; } object? At(int i); Array Items { get; } }
public sealed class Grow<T> : IGrow
{
    T[] _a = new T[0];
    int _n;
    public void Push(object o) { if (_n == _a.Length) { var b = new T[_a.Length == 0 ? 1 : 2 * _a.Length]; for (int i = 0; i < _n; i++) b[i] = _a[i]; _a = b; } _a[_n++] = (T)o; }
    public int Capacity => _a.Length;
    public object? At(int i) => _a[i];
    public Array Items => _a;
}

static class Program
{
    static Type T(string n) => Type.GetType(n)!;

    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Small), typeof(Mid), typeof(Big) });
        Type small = T("Small"), mid = T("Mid"), big = T("Big");
        var e = Array.CreateInstance(mid, 0);
        Console.WriteLine(e.GetType() + " " + e.Length + " " + ((Array)e.Clone()).Length);
        var one = Array.CreateInstance(big, 1);
        one.SetValue(new Big { M = 1.5m, S = "only" }, 0);
        Console.WriteLine(one.GetValue(0) + " " + ((Array)((Array)one.Clone()).Clone()).GetValue(0));
        var large = Array.CreateInstance(mid, 20000);
        for (int i = 0; i < large.Length; i += 997) large.SetValue(new Mid { A = i, B = -i }, i);
        Console.WriteLine(large.Length + " " + large.GetValue(19940) + " " + large.GetValue(19941));
        // (many alive at once: the table grows past its first size)
        var types = new[] { small, mid, big };
        var all = new Array[300];
        for (int i = 0; i < all.Length; i++)
        {
            all[i] = Array.CreateInstance(types[i % 3], 1 + i % 4);
            all[i].SetValue(i % 3 == 0 ? new Small { B = (byte)i } : i % 3 == 1 ? new Mid { A = i, B = i } : new Big { M = i, S = "b" + i }, 0);
        }
        long sum = 0;
        foreach (var a in all) sum += a.Length;
        Console.WriteLine("alive " + all.Length + " elements " + sum + " " + all[299].GetValue(0) + " " + all[150].GetType());
        // (freed out of order, then their space taken by arrays of the next type)
        for (int i = 0; i < all.Length; i += 2) all[i] = null!;
        GC.Collect();
        for (int i = 0; i < all.Length; i += 2)
        {
            all[i] = Array.CreateInstance(types[(i + 1) % 3], 1 + i % 4);
            all[i].SetValue((i + 1) % 3 == 0 ? new Small { B = (byte)(i + 7) } : (i + 1) % 3 == 1 ? new Mid { A = -i, B = 7 } : new Big { M = -i, S = "r" + i }, 0);
        }
        bool ok = true;
        for (int i = 0; i < all.Length; i++)
        {
            int k = i % 2 == 0 ? (i + 1) % 3 : i % 3;
            if (all[i].GetType() != types[k].MakeArrayType() || all[i].Length != 1 + i % 4) { ok = false; Console.WriteLine("wrong " + i + " " + all[i].GetType()); }
            var c = (Array)all[i].Clone();
            if (!Equals(c.GetValue(0)?.ToString(), all[i].GetValue(0)?.ToString())) { ok = false; Console.WriteLine("clone " + i); }
        }
        Console.WriteLine("reused " + ok + " " + all[0].GetType() + " " + all[0].GetValue(0) + " " + all[2].GetValue(0) + " " + all[1].GetValue(0));
        // (growth in universal code)
        foreach (var t in types)
        {
            var g = (IGrow)Activator.CreateInstance(typeof(Grow<>).MakeGenericType(t))!;
            for (int i = 0; i < 37; i++) g.Push(Activator.CreateInstance(t)!);
            Console.WriteLine(g.GetType() + " capacity " + g.Capacity + " " + g.Items.GetType() + " " + g.At(36));
        }
    }
}
