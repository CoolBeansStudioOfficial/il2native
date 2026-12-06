// live: 0
// A universal value whose references sit in a nested struct (D1): Cell<Outer> is made at run time, and Outer holds an Inner whose field
// points back at the cell. The descriptor's reference offsets cover the nested field, so the cycle runs through it. Each round drops the
// cycle; the heap check requires all of it freed. The output is .NET's.
using System;

public struct Inner { public int A; public object? Back; }
public struct Outer { public long Pad; public Inner In; public string? Name; }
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
    static ICell Make() => (ICell)Activator.CreateInstance(typeof(Cell<>).MakeGenericType(Type.GetType(Name("Outer"))!))!;

    static void Main()
    {
        GC.KeepAlive(typeof(Outer));
        long sum = 0;
        for (int round = 0; round < 6; round++)
        {
            var c = Make();
            c.SetFrom(new Outer { Pad = round, In = new Inner { A = 2 * round, Back = c }, Name = "n" + round });
            var o = (Outer)c.Boxed();
            sum += o.Pad + o.In.A + o.Name!.Length + (ReferenceEquals(o.In.Back, c) ? 50 : 0);
        }
        Console.WriteLine(sum);
    }
}
