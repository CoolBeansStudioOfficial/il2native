// Universal shared code over made value types of every primitive kind (docs/design/SHIFT-4.md 2.2.3): narrow, signed, 64-bit and
// floating results read back from the adapter's buffer, an enum through its underlying type, and a Nullable<T> as a struct value, whose
// box is null without a value (the folds that take a box for not null ask Kinds.BoxMayBeNull).
using System;
public enum Color : short { Red = -2, Green = 7 }
public interface IGet<T> { T Get(); void Put(T v); T Twice(T a, T b); string Hash(T a); }
public sealed class Holder<T> : IGet<T>
{
    public T Value = default!;
    public T Get() => Value;
    public void Put(T v) { Value = v; }
    public T Twice(T a, T b) => (object?)a is null ? b : a;
    public string Hash(T a)
    {
        object o = a!;
        try { return o.GetHashCode().ToString() + " " + o.Equals(o); } catch (NullReferenceException e) { return e.GetType().Name; }
    }
}
static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static IGet<T> Make<T>(string name) => (IGet<T>)Activator.CreateInstance(typeof(Holder<>).MakeGenericType(Type.GetType(Name(name))!))!;
    static void Show<T>(IGet<T> g, T v, T w)
    {
        Console.WriteLine(g.Get());
        g.Put(v);
        Console.WriteLine($"{g.Get()} {g.Twice(w, v)} {g.GetType().Name}");
    }
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Color), typeof(byte), typeof(sbyte), typeof(char), typeof(long), typeof(float), typeof(double), typeof(int?) });
        Show(Make<byte>("System.Byte"), (byte)250, (byte)1);
        Show(Make<sbyte>("System.SByte"), (sbyte)-5, (sbyte)-128);
        Show(Make<char>("System.Char"), 'z', '￾');
        Show(Make<long>("System.Int64"), long.MinValue + 3, 1L << 40);
        Show(Make<float>("System.Single"), 1.5f, -0.25f);
        Show(Make<double>("System.Double"), Math.PI, double.NegativeInfinity);
        Show(Make<Color>("Color"), Color.Red, Color.Green);
        var n = (IGet<int?>)Activator.CreateInstance(typeof(Holder<>).MakeGenericType(typeof(Nullable<>).MakeGenericType(Type.GetType(Name("System.Int32"))!)))!;
        Console.WriteLine(n.Get().HasValue);
        n.Put(12);
        Console.WriteLine($"{n.Get()} {n.Twice(null, 5)} {n.Twice(3, null)}");
        Console.WriteLine($"{n.Hash(null)} {n.Hash(9)}");
    }
}
