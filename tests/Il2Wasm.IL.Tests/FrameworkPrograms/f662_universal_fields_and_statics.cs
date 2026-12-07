// Universal shared code (docs/design/SHIFT-4.md 2.2): a template with two fields of T, a static method over ref T (its context from the
// runtime-determined lookup), constrained ToString/GetHashCode/Equals and `is` patterns on T, run for a struct with a counted string and for int.
using System;
public struct Point { public int X, Y; public string? Tag; public override string ToString() => $"({X},{Y},{Tag})"; }
public interface IShow { string Show(); }
public sealed class Box2<T> : IShow
{
    public T A = default!, B = default!;
    public void Put(T a, T b) { A = a; Swap(ref a, ref b); B = a; }
    static void Swap(ref T x, ref T y) { T t = x; x = y; y = t; }
    public T Pick(bool first) => first ? A : B;
    public string Show() => "A=" + A.ToString() + " B=" + B!.ToString() + " h=" + (A!.GetHashCode() == B!.GetHashCode()) + " eq=" + A.Equals(B) + " " + Describe(A);
    static string Describe(T v) => v is Point p ? "point " + p.X : v is int i ? "int " + i : "other";
}
static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Point), typeof(int) });
        foreach (var name in new[] { "Point", "System.Int32" }) try
        {
            var t = typeof(Box2<>).MakeGenericType(Type.GetType(name)!);
            var o = Activator.CreateInstance(t)!;
            object a = name == "Point" ? new Point { X = 1, Tag = "a" } : 7, b = name == "Point" ? new Point { X = 2, Tag = "b" } : 9;
            t.GetMethod("Put")!.Invoke(o, new[] { a, b });
            Console.WriteLine(((IShow)o).Show());
            Console.WriteLine(t.GetMethod("Pick")!.Invoke(o, new object[] { true }) + " " + t.GetMethod("Pick")!.Invoke(o, new object[] { false }));
        } catch (Exception e) { Console.WriteLine(e.InnerException ?? e); }
    }
}
