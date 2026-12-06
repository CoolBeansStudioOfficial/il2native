// live: 0
// A universal value set by reflection (D1): FieldInfo.SetValue writes a made Cell<S>'s Value from a box whose field points back at the
// cell, and FieldInfo.GetValue reads it back. The store is made through the descriptor at run time; the cycle it closes must be collected
// (the heap check). The output is .NET's.
using System;

public struct S { public object? Back; public int N; }
public sealed class Cell<T> { public T Value = default!; public int Sets; }

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());

    static void Main()
    {
        GC.KeepAlive(typeof(S));
        var t = typeof(Cell<>).MakeGenericType(Type.GetType(Name("S"))!);
        var f = t.GetField("Value")!;
        long sum = 0;
        for (int round = 0; round < 5; round++)
        {
            var c = Activator.CreateInstance(t)!;
            f.SetValue(c, new S { Back = c, N = round });
            t.GetField("Sets")!.SetValue(c, round + 1);
            var s = (S)f.GetValue(c)!;
            sum += s.N * 10 + (int)t.GetField("Sets")!.GetValue(c)! + (ReferenceEquals(s.Back, c) ? 100 : 0);
        }
        Console.WriteLine(sum);
    }
}
