// Universal shared code's dispatch adapters (docs/design/SHIFT-4.md 2.2.3): an interface over T called with exact signatures on templates
// made at run time, for a struct (its convention agrees: by address) and for int (stored to a slot, its result read back from a buffer).
using System;
public struct Point { public int X, Y; public string? Tag; public override string ToString() => $"({X},{Y},{Tag})"; }
public interface IGet<T> { T Get(); void Put(T v); }
public sealed class Holder<T> : IGet<T>
{
    public T Value = default!;
    public T Get() => Value;
    public void Put(T v) { Value = v; }
}
static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Point), typeof(int) });
        IGet<Point> gp = (IGet<Point>)Activator.CreateInstance(typeof(Holder<>).MakeGenericType(Type.GetType(Name("Point"))!))!;
        gp.Put(new Point { X = 3, Tag = "t" });
        Console.WriteLine(gp.Get());
        IGet<int> gi = (IGet<int>)Activator.CreateInstance(typeof(Holder<>).MakeGenericType(Type.GetType(Name("System.Int32"))!))!;
        gi.Put(41);
        Console.WriteLine(gi.Get() + 1);
    }
}
