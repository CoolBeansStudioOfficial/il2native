// live: 0
// Counted references inside a universal value (D1): each store into a made Cell<S> releases the old value's references and counts the new
// ones (UniversalCounts and UniversalStore over S's descriptor), a copy read out keeps its own, and a value overwritten while a copy of it is
// still held must not free what the copy refers to. The strings and nodes are all freed at the end (the heap check). The output is .NET's.
using System;

public sealed class Node { public int Id; public Node? Next; }
public struct S { public Node? A; public string? B; public Node? C; public long N; }
public interface ICell { void SetFrom(object o); object Boxed(); void Swap(ICell other); void Clear(); }
public sealed class Cell<T> : ICell
{
    public T Value = default!;
    public void SetFrom(object o) { Value = (T)o; }
    public object Boxed() => Value!;
    public void Swap(ICell other) { var o = (Cell<T>)other; (Value, o.Value) = (o.Value, Value); }
    public void Clear() { Value = default!; }
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static ICell Make() => (ICell)Activator.CreateInstance(typeof(Cell<>).MakeGenericType(Type.GetType(Name("S"))!))!;

    static void Main()
    {
        GC.KeepAlive(typeof(S));
        var a = Make(); var b = Make();
        long sum = 0;
        object? kept = null;
        for (int i = 0; i < 20; i++)
        {
            var n = new Node { Id = i, Next = new Node { Id = 100 + i } };
            a.SetFrom(new S { A = n, B = "b" + i, C = n.Next, N = i });
            if (i % 4 == 0) kept = a.Boxed();
            if (i % 3 == 0) a.Swap(b);
            if (i % 5 == 0) b.Clear();
            var s = (S)a.Boxed();
            sum += (s.A?.Id ?? -1) + (s.C?.Id ?? -1) + (s.B?.Length ?? 0) + s.N;
        }
        var k = (S)kept!;
        Console.WriteLine(sum + " " + k.A!.Id + " " + k.A.Next!.Id + " " + k.B);
    }
}
