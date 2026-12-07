// Made vectors of value types in universal code (shift 4 piece C step 2, docs/design/SHIFT-4.md 2.3; lead 2026-12-06 215441): a program generic
// class over T[] made by MakeGenericType over three of the program's value types named only by strings (one holding a reference, one of 12 bytes
// with a long, one primitive), and over an enum and a nested struct: `new T[n]` grows the store (Array.Copy into the new array), elements are
// read, stored and taken by reference, a removal moves the tail within one array (Array.Copy onto itself) and clears the last, Array.Clear;
// the arrays' exact types and their elements seen through Array (GetValue, Clone, Array.Copy into an Array.CreateInstance of the type); the
// errors: an index outside the bounds, a store of the wrong type. The objects the elements hold are finalized once the stores go.
using System;

public sealed class Node { public static int Finalized; public int Id; ~Node() { Finalized++; } public override string ToString() => "n" + Id; }
public struct Pt { public int X; public Node? Tag; public override string ToString() => X + ":" + (Tag?.ToString() ?? "-"); }
public struct Pair { public long A; public int B; public override string ToString() => A + "/" + B; }
public enum Mood : byte { Calm, Bright, Grim }
public struct Outer { public Pair P; public Pt Q; public short S; public override string ToString() => "{" + P + " " + Q + " " + S + "}"; }

public interface IBag { void Add(object o); object? Get(int i); void Set(int i, object o); int Count { get; } Array Raw { get; } void RemoveAt(int i); void Clear(); object Snapshot(); object? Swap(int i, int j); }

public sealed class Bag<T> : IBag
{
    T[] _items = new T[2];
    int _n;
    public void Add(object o)
    {
        if (_n == _items.Length) { var b = new T[_n * 2]; Array.Copy(_items, b, _n); _items = b; }
        _items[_n++] = (T)o;
    }
    public object? Get(int i) => _items[i];
    public void Set(int i, object o) { _items[i] = (T)o; }
    public int Count => _n;
    public Array Raw => _items;
    public void RemoveAt(int i) { _n--; if (i < _n) Array.Copy(_items, i + 1, _items, i, _n - i); _items[_n] = default!; }
    public void Clear() { Array.Clear(_items, 0, _n); _n = 0; }
    public object Snapshot() { var c = new T[_n]; for (int i = 0; i < _n; i++) { ref T r = ref _items[i]; c[i] = r; } return c; }
    public object? Swap(int i, int j) { ref T a = ref _items[i]; ref T b = ref _items[j]; (a, b) = (b, a); return _items[i]; }
}

static class Program
{
    static string Try(Func<object?> f) { try { return (f() ?? "null").ToString()!; } catch (Exception e) { return e.GetType().Name + ": " + e.Message; } }

    static void Run(string n, Func<int, object> make)
    {
        var t = Type.GetType(n)!;
        var b = (IBag)Activator.CreateInstance(typeof(Bag<>).MakeGenericType(t))!;
        for (int i = 0; i < 6; i++) b.Add(make(i));
        Console.WriteLine(b.GetType() + " count " + b.Count + " [2] " + b.Get(2) + " raw " + b.Raw.GetType() + " " + b.Raw.Length + " " + b.Raw.GetType().GetElementType());
        b.RemoveAt(1);
        Console.WriteLine("  after remove: " + b.Get(0) + " " + b.Get(1) + " " + b.Get(4) + " " + b.Count + " tail " + b.Raw.GetValue(5));
        Console.WriteLine("  swap: " + b.Swap(0, 4) + " " + b.Get(4));
        Console.WriteLine("  bad: " + Try(() => b.Get(40)) + " | " + Try(() => b.Get(-1)) + " | " + Try(() => { b.Set(0, "x"); return 1; }));
        var s = (Array)b.Snapshot();
        Console.WriteLine("  " + s.GetType() + " " + s.Length + " " + s.GetValue(1) + " clone " + ((Array)s.Clone()).GetValue(2) + " " + (s.GetType() == b.Raw.GetType()));
        var c = Array.CreateInstance(t, 3);
        Array.Copy(s, 1, c, 0, 3);
        Console.WriteLine("  copy " + c.GetValue(0) + " " + c.GetValue(2) + " " + (c.GetType() == s.GetType()) + " is " + (c is Array) + " " + c.Rank);
        b.Clear();
        Console.WriteLine("  cleared " + b.Count + " " + b.Raw.GetValue(0));
    }

    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Pt), typeof(Pair), typeof(Mood), typeof(Outer) });
        Run("Pt", i => new Pt { X = i, Tag = new Node { Id = i } });
        Run("Pair", i => new Pair { A = i * 10L, B = -i });
        Run("System.Int32", i => i * 3);
        Run("Mood", i => (Mood)(i % 3));
        Run("Outer", i => new Outer { P = new Pair { A = i, B = i * i }, Q = new Pt { X = -i, Tag = new Node { Id = 100 + i } }, S = (short)(7 * i) });
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("finalized " + Node.Finalized);
    }
}
