// live: 0
// A cycle through a made value array's element (shift 4 piece C step 2; lead 2026-12-06 215441): a universal Bag<T> over a struct the program
// names only by a string holds its elements in a T[] over the universal array; each element holds a node that holds the bag, so bag -> array ->
// element -> node -> bag. Elements are replaced, removed (a move within the array) and cleared while the cycle lives; each round drops the bag,
// and every node is freed and finalized (the heap check at exit).
using System;

public sealed class Node { public static int Finalized; public object? Back; public int Id; ~Node() { Finalized++; } }
public struct Slot { public Node? N; public int K; }
public interface IBag { void Add(object o); void Set(int i, object o); void RemoveAt(int i); int Count { get; } object? Get(int i); }
public sealed class Bag<T> : IBag
{
    T[] _a = new T[2];
    int _n;
    public void Add(object o) { if (_n == _a.Length) { var b = new T[2 * _n]; Array.Copy(_a, b, _n); _a = b; } _a[_n++] = (T)o; }
    public void Set(int i, object o) { _a[i] = (T)o; }
    public void RemoveAt(int i) { _n--; Array.Copy(_a, i + 1, _a, i, _n - i); _a[_n] = default!; }
    public int Count => _n;
    public object? Get(int i) => _a[i];
}

static class Program
{
    static void Round(Type t, int r)
    {
        var b = (IBag)Activator.CreateInstance(typeof(Bag<>).MakeGenericType(t))!;
        for (int i = 0; i < 7; i++) b.Add(new Slot { N = new Node { Back = b, Id = 10 * r + i }, K = i });
        b.Set(3, new Slot { N = new Node { Back = b, Id = -r }, K = 30 });
        b.RemoveAt(1);
        b.Set(0, new Slot { K = -1 });
        int sum = 0;
        for (int i = 0; i < b.Count; i++) sum += ((Slot)b.Get(i)!).N?.Id ?? 0;
        Console.WriteLine("round " + r + ": count " + b.Count + " sum " + sum);
    }

    static void Main()
    {
        GC.KeepAlive(typeof(Slot));
        var t = Type.GetType("Sl" + "ot")!;
        for (int r = 0; r < 4; r++) Round(t, r);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("finalized " + Node.Finalized);
    }
}
