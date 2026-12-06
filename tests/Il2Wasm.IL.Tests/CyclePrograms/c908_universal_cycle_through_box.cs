// live: 0
// A cycle through a boxed universal value (D1): a Cell<S>'s value holds a box of another S, whose field points back at the cell. The
// box is made by the universal template's own code (Boxed, over S's descriptor), so the cycle runs cell -> value -> box -> cell. Dropped
// every round; the heap check requires all of it freed. The output is .NET's.
using System;

public struct S { public object? Ref; public int Id; }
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
        long sum = 0;
        for (int round = 0; round < 5; round++)
        {
            var c = Make();
            c.SetFrom(new S { Ref = c, Id = round });
            object box = c.Boxed();
            c.SetFrom(new S { Ref = box, Id = 10 + round });
            var outer = (S)c.Boxed();
            var inner = (S)outer.Ref!;
            sum += outer.Id * 7 + inner.Id + (ReferenceEquals(inner.Ref, c) ? 1000 : 0);
        }
        Console.WriteLine(sum);
    }
}
