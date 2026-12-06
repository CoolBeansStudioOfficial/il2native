// live: 0
// A made Cell<S> held by a static and by its own value (D1): while the static holds it the cycle is live; the static is cleared and the
// cycle is freed. A second cell is reached only through the first one's value and must be freed with it (the heap check). The output is
// .NET's.
using System;

public struct S { public object? Self; public object? Other; public string? Name; }
public interface ICell { void SetFrom(object o); object Boxed(); }
public sealed class Cell<T> : ICell
{
    public T Value = default!;
    public void SetFrom(object o) { Value = (T)o; }
    public object Boxed() => Value!;
}

static class Program
{
    static ICell? s_root;
    static string Name(string s) => new string(s.ToCharArray());
    static ICell Make() => (ICell)Activator.CreateInstance(typeof(Cell<>).MakeGenericType(Type.GetType(Name("S"))!))!;

    static void Main()
    {
        GC.KeepAlive(typeof(S));
        for (int round = 0; round < 4; round++)
        {
            var second = Make();
            s_root = Make();
            second.SetFrom(new S { Self = second, Other = s_root, Name = "second" + round });
            s_root.SetFrom(new S { Self = s_root, Other = second, Name = "root" + round });
            var r = (S)s_root.Boxed();
            var o = (S)((ICell)r.Other!).Boxed();
            Console.WriteLine(r.Name + " " + o.Name + " " + ReferenceEquals(o.Other, s_root) + " " + ReferenceEquals(r.Self, s_root));
            s_root = null;
        }
    }
}
