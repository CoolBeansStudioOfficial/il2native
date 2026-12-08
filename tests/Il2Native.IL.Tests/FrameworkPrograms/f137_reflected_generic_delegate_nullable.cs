// A delegate made by MakeGenericMethod + CreateDelegate (how the expression interpreter makes its lambdas' delegates) over
// Nullable results and arguments: the result is the nullable, not a default.
using System;
using System.Reflection;

public enum Code : long { High = 1L << 40 }

sealed class Holder
{
    public object Value;
    public TRet Run1<T0, TRet>(T0 a) => (TRet)Value;
    public TRet Run0<TRet>() => (TRet)Value;
    public void Run2<T0, T1>(T0 a, T1 b) { }
}

static class Program
{
    static void Main()
    {
        var h = new Holder();
        var run1 = typeof(Holder).GetMethod("Run1");
        var run0 = typeof(Holder).GetMethod("Run0");

        h.Value = 42;
        var d = (Func<string, int?>)run1.MakeGenericMethod(typeof(string), typeof(int?)).CreateDelegate(typeof(Func<string, int?>), h);
        Console.WriteLine(d("x"));
        h.Value = null;
        Console.WriteLine(d("x").HasValue);
        h.Value = 1L << 40;
        var dl = (Func<string, long?>)run1.MakeGenericMethod(typeof(string), typeof(long?)).CreateDelegate(typeof(Func<string, long?>), h);
        Console.WriteLine(dl("x"));
        h.Value = Code.High;
        var de = (Func<string, Code?>)run1.MakeGenericMethod(typeof(string), typeof(Code?)).CreateDelegate(typeof(Func<string, Code?>), h);
        Console.WriteLine(de("x"));
        h.Value = 5;
        var d0 = (Func<int?>)run0.MakeGenericMethod(typeof(int?)).CreateDelegate(typeof(Func<int?>), h);
        Console.WriteLine(d0());
        h.Value = 6;
        Console.WriteLine(run0.MakeGenericMethod(typeof(int?)).Invoke(h, null));
        h.Value = null;
        Console.WriteLine(run0.MakeGenericMethod(typeof(int?)).Invoke(h, null) == null);
    }
}
