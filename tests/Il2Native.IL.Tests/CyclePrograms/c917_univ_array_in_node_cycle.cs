// live: 0
// A universal class whose field is a T[] of a made value type, in a ring of such objects (shift 4 piece C step 2): Ring<T>.Items holds structs
// whose node points to the next ring; the last closes the ring. Items grow (new T[] in universal code, the old array let go), an element's node
// is swapped by reference (ldelema), and the ring is dropped: every node is finalized.
using System;

public sealed class Node { public static int Finalized; public object? Next; public int Id; ~Node() { Finalized++; } }
public struct Link { public Node? N; public int W; }
public interface IRing { void Put(object o); void SwapFirstLast(); int Weight(); }
public sealed class Ring<T> : IRing
{
    public T[] Items = new T[1];
    int _n;
    public void Put(object o) { if (_n == Items.Length) { var b = new T[Items.Length + 2]; for (int i = 0; i < _n; i++) b[i] = Items[i]; Items = b; } Items[_n++] = (T)o; }
    public void SwapFirstLast() { ref T a = ref Items[0]; ref T z = ref Items[_n - 1]; var t = a; a = z; z = t; }
    public int Weight() { int w = 0; for (int i = 0; i < _n; i++) w += ((Link)(object)Items[i]!).W; return w; }
}

static class Program
{
    static void Round(Type rt, int round)
    {
        var rings = new IRing[4];
        for (int i = 0; i < rings.Length; i++) rings[i] = (IRing)Activator.CreateInstance(rt)!;
        for (int i = 0; i < rings.Length; i++)
            for (int k = 0; k < 4; k++) rings[i].Put(new Link { N = new Node { Next = rings[(i + 1) % rings.Length], Id = k }, W = i * 10 + k });
        rings[1].SwapFirstLast();
        int w = 0;
        foreach (var r in rings) w += r.Weight();
        Console.WriteLine("round " + round + " weight " + w);
    }

    static void Main()
    {
        GC.KeepAlive(typeof(Link));
        var rt = typeof(Ring<>).MakeGenericType(Type.GetType("Li" + "nk")!);
        for (int round = 0; round < 3; round++) Round(rt, round);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("finalized " + Node.Finalized);
    }
}
