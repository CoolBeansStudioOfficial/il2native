// live: 0
// A made cell with a universal field between fields of fixed types (D1): Cell<T> has a reference field before and after its T, so the
// object's layout is made at run time around T's size. Cells over int, an enum and a struct point at each other through the fixed
// reference fields: a ring that the cycle groups must collect, its counts kept whatever T's size is. The output is .NET's.
using System;

public enum Color : byte { Red = 1, Blue = 9 }
public struct P { public string? S; public int N; }
public interface ICell { void SetFrom(object o); object Boxed(); object? Next { get; set; } string Text { get; } }
public sealed class Cell<T> : ICell
{
    public object? Before;
    public T Value = default!;
    public string Tag = "";
    public void SetFrom(object o) { Value = (T)o; Tag = "t" + o; }
    public object Boxed() => Value!;
    public object? Next { get => Before; set => Before = value; }
    public string Text => Tag + ":" + Value;
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static ICell Make(string arg) => (ICell)Activator.CreateInstance(typeof(Cell<>).MakeGenericType(Type.GetType(Name(arg))!))!;

    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Color), typeof(int), typeof(P) });
        for (int round = 0; round < 3; round++)
        {
            var a = Make("System.Int32"); var b = Make("Color"); var c = Make("P");
            a.SetFrom(40 + round); b.SetFrom(Color.Blue); c.SetFrom(new P { S = "p" + round, N = round });
            a.Next = b; b.Next = c; c.Next = a;
            var x = a;
            for (int i = 0; i < 4; i++) { Console.Write(x.Text + " "); x = (ICell)x.Next!; }
            Console.WriteLine(((P)c.Boxed()).S);
        }
    }
}
