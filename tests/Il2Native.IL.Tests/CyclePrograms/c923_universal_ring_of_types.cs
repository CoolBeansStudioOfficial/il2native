// live: 0
// A ring through cells made over three different structs (D1): each value's reference field points at the next cell, whose T is
// another struct with another layout and descriptor. The ring is closed, walked and dropped every round; the heap check requires all
// of it freed. The output is .NET's.
using System;

public struct A { public object? Next; public int X; }
public struct B { public long Y; public object? Next; public string? S; }
public struct C { public byte Z; public object? Next; }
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
    static ICell Make(string arg) => (ICell)Activator.CreateInstance(typeof(Cell<>).MakeGenericType(Type.GetType(Name(arg))!))!;

    static object? Next(object v) => v switch { A a => a.Next, B b => b.Next, C c => c.Next, _ => null };

    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(A), typeof(B), typeof(C) });
        for (int round = 0; round < 4; round++)
        {
            var a = Make("A"); var b = Make("B"); var c = Make("C");
            a.SetFrom(new A { Next = b, X = round });
            b.SetFrom(new B { Y = 1L << (20 + round), Next = c, S = "b" + round });
            c.SetFrom(new C { Z = (byte)(200 + round), Next = a });
            ICell x = a;
            string walk = "";
            for (int i = 0; i < 5; i++) { var v = x.Boxed(); walk += v.GetType().Name; x = (ICell)Next(v)!; }
            Console.WriteLine(walk + " " + ((B)b.Boxed()).Y + " " + ((C)c.Boxed()).Z);
        }
    }
}
