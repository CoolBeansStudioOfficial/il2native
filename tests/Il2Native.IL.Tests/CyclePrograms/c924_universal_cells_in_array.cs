// live: 0
// Made cells held by an array whose values refer back to the array (D1): array -> cell -> universal value -> array, a cycle through an
// array's elements and a universal field. Some cells are replaced and some values cleared while the cycle is live; it is dropped at the
// end of each round and must be freed (the heap check). The output is .NET's.
using System;

public struct S { public object? Owner; public int Id; public string? Tag; }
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

    static void Main()
    {
        GC.KeepAlive(typeof(S));
        for (int round = 0; round < 3; round++)
        {
            var cells = new ICell[5];
            for (int i = 0; i < cells.Length; i++) { cells[i] = Make(); cells[i].SetFrom(new S { Owner = cells, Id = i, Tag = "c" + i }); }
            cells[2] = Make(); cells[2].SetFrom(new S { Owner = cells, Id = 20 + round });
            cells[4].SetFrom(new S { Id = -1 });
            int sum = 0, owned = 0;
            foreach (var c in cells) { var s = (S)c.Boxed(); sum += s.Id; if (ReferenceEquals(s.Owner, cells)) owned++; }
            Console.WriteLine(round + " " + sum + " " + owned + " " + ((S)cells[1].Boxed()).Tag);
        }
    }
}
