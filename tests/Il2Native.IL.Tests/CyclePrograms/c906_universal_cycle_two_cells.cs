// live: 0
// Two cells made at run time over the same struct point at each other through their universal values (D1): a ring of two Cell<S> whose
// only references to each other live in S fields laid out at run time. A ring of three and a ring with a self loop follow. Each is dropped
// and must be freed (the heap check). The output is .NET's.
using System;

public struct S { public object? Next; public int Id; }
public interface ICell { void SetFrom(object o); object Boxed(); }
public sealed class Cell<T> : ICell
{
    public T Value = default!;
    public void SetFrom(object o) { Value = (T)o; }
    public object Boxed() => Value!;
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static ICell Make() => (ICell)Activator.CreateInstance(typeof(Cell<>).MakeGenericType(Type.GetType(Name("S"))!))!;

    static int Walk(ICell c, int steps)
    {
        int sum = 0;
        for (int i = 0; i < steps; i++) { var s = (S)c.Boxed(); sum = sum * 3 + s.Id; c = (ICell)s.Next!; }
        return sum;
    }

    static void Main()
    {
        GC.KeepAlive(typeof(S));
        for (int n = 1; n <= 3; n++)
        {
            var cells = new ICell[n];
            for (int i = 0; i < n; i++) cells[i] = Make();
            for (int i = 0; i < n; i++) cells[i].SetFrom(new S { Next = cells[(i + 1) % n], Id = i + 1 });
            Console.WriteLine(n + " " + Walk(cells[0], 7));
        }
    }
}
