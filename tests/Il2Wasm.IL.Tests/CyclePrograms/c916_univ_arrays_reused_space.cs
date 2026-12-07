// live: 0
// Universal arrays freed and their space taken by arrays of other element types (shift 4 piece C step 2; lead 2026-12-06 215441: a stale
// side-table entry for a reused address would give the new array the old one's type): each round makes a universal Store<T> over each of three
// structs (named only by strings) whose T[] is in a cycle (each element's node holds its store), checks every array's GetType() and elements,
// and drops them; the next round's stores take the freed space with other element types. Every node is finalized.
using System;

public sealed class Node { public static int Finalized; public object? Back; public int Id; ~Node() { Finalized++; } public override string ToString() => "n" + Id; }
public struct A1 { public Node? N; public override string ToString() => "a" + N; }
public struct B2 { public long L; public Node? N; public override string ToString() => "b" + L + N; }
public struct C3 { public byte X; public Node? N; public short S; public override string ToString() => "c" + X + N + S; }

public interface IStore { void Fill(int n, Func<int, IStore, object> make); Array Items { get; } object? First { get; } }
public sealed class Store<T> : IStore
{
    T[] _a = new T[0];
    public void Fill(int n, Func<int, IStore, object> make) { _a = new T[n]; for (int i = 0; i < n; i++) _a[i] = (T)make(i, this); }
    public Array Items => _a;
    public object? First => _a[0];
}

static class Program
{
    static object Make(Type t, int id, IStore s)
    {
        var n = new Node { Back = s, Id = id };
        return t.Name == "A1" ? new A1 { N = n } : t.Name == "B2" ? new B2 { L = id, N = n } : new C3 { X = (byte)id, N = n, S = (short)-id };
    }

    static void Round(Type[] types, int r)
    {
        var stores = new IStore[12];
        for (int i = 0; i < stores.Length; i++)
        {
            var t = types[(r + i) % 3];
            stores[i] = (IStore)Activator.CreateInstance(typeof(Store<>).MakeGenericType(t))!;
            stores[i].Fill(1 + i % 3, (k, s) => Make(t, 100 * r + 10 * i + k, s));
        }
        bool ok = true;
        for (int i = 0; i < stores.Length; i++)
        {
            var t = types[(r + i) % 3];
            var a = stores[i].Items;
            if (a.GetType() != t.MakeArrayType() || a.Length != 1 + i % 3 || stores[i].First!.GetType() != t || a.GetValue(a.Length - 1)!.GetType() != t) ok = false;
        }
        Console.WriteLine("round " + r + " " + ok + " " + stores[0].Items.GetType() + " " + stores[0].First + " " + stores[11].Items.GetValue(stores[11].Items.Length - 1));
    }

    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(A1), typeof(B2), typeof(C3) });
        var types = new[] { Type.GetType("A" + 1)!, Type.GetType("B" + 2)!, Type.GetType("C" + 3)! };
        for (int r = 0; r < 6; r++) { Round(types, r); GC.Collect(); }
        GC.WaitForPendingFinalizers();
        Console.WriteLine("finalized " + Node.Finalized);
    }
}
