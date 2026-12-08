// `value is IFormattable` and its kind, over a generic T that is a value type, are answered when the program is
// compiled (the type system says what a T converts to), with no box: the box is not made when nothing else uses it.
// Each answer is .NET's: interfaces a type has and has not, variance, object and ValueType, enums, structs, a Nullable's
// null and its value, a type argument that is a class, and a cast that must throw. IL2NATIVE_NO_BOX_CAST_FOLD=1: tested at run time.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

enum Color { Red, Green }
struct Plain { public int X; }
struct Fmt : IFormattable { public int X; public string ToString(string f, IFormatProvider p) => "fmt" + X; }
struct Eq : IEquatable<Eq>, IComparable<Eq> { public int X; public bool Equals(Eq o) => X == o.X; public int CompareTo(Eq o) => X.CompareTo(o.X); }
interface IVar<out T> { T Get(); }
struct Cov : IVar<string> { public string Get() => "cov"; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Kinds<T>(T v)
    {
        var s = "";
        if (v is IFormattable) s += "F";
        if (v is ISpanFormattable) s += "S";
        if (v is IComparable) s += "C";
        if (v is IComparable<T>) s += "Ct";
        if (v is IEquatable<T>) s += "Et";
        if (v is IDisposable) s += "D";
        if (v is IVar<object>) s += "V";
        if (v is object) s += "O";
        if (v is ValueType) s += "VT";
        if (v is Enum) s += "E";
        if (v is string) s += "Str";
        if (v is int) s += "I";
        if (v is Color) s += "Col";
        return s;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Cast<T>(T v)
    {
        try { var f = (IFormattable)(object)v; return "cast " + (f != null); }
        catch (InvalidCastException) { return "no cast"; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Fmt2<T>(T v) => v is IFormattable f ? f.ToString(null, null) : "plain";

    interface IInc { int Inc(); }
    struct Counter : IInc { public int N; public int Inc() => ++N; }
    interface IFill { bool Fill(Span<char> d, out int w); }
    struct Num : IFill { public int V; public bool Fill(Span<char> d, out int w) { var s = V.ToString(); w = s.Length; if (s.Length > d.Length) return false; s.AsSpan().CopyTo(d); return true; } }

    // an interface call on a box: the value's own method, on a copy (a call that changes the value changes the box only)
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Calls<T>(T v) where T : struct
    {
        var s = "";
        if (v is IInc) { s += ((IInc)v).Inc() + "," + ((IInc)v).Inc(); }
        if (v is IFill) { var buf = new char[8]; var ok = ((IFill)v).Fill(buf, out var w); s += ok + ":" + new string(buf, 0, w); var small = new char[1]; s += "/" + ((IFill)v).Fill(small, out var w2) + w2; }
        if (v is IComparable c) s += "|" + c.CompareTo(v);
        if (v is IFormattable f) s += "|" + f.ToString(null, null);
        s += "|" + ((object)v).ToString() + ((object)v).GetHashCode().GetType().Name + ((object)v).Equals(v);
        return s;
    }

    static int Main()
    {
        var cnt = new Counter { N = 5 };
        Console.WriteLine("calls " + Calls(cnt) + " " + cnt.N + " " + Calls(new Num { V = 12345 }) + " " + Calls(77) + " " + Calls(Color.Green) + " " + Calls(new Plain { X = 3 }));
        Console.WriteLine("int " + Kinds(5));
        Console.WriteLine("long " + Kinds(5L));
        Console.WriteLine("double " + Kinds(1.5));
        Console.WriteLine("char " + Kinds('c'));
        Console.WriteLine("bool " + Kinds(true));
        Console.WriteLine("enum " + Kinds(Color.Green));
        Console.WriteLine("plain " + Kinds(new Plain { X = 1 }));
        Console.WriteLine("fmt " + Kinds(new Fmt { X = 1 }));
        Console.WriteLine("eq " + Kinds(new Eq { X = 2 }));
        Console.WriteLine("cov " + Kinds(new Cov()));
        Console.WriteLine("nullable " + Kinds((int?)5) + " | " + Kinds((int?)null));
        Console.WriteLine("string " + Kinds("s"));
        Console.WriteLine("list " + Kinds(new List<int>()));
        Console.WriteLine("tuple " + Kinds((1, 2)));
        Console.WriteLine("cast " + Cast(5) + " " + Cast(new Plain()) + " " + Cast(new Fmt()) + " " + Cast(Color.Red));
        Console.WriteLine("fmt2 " + Fmt2(7) + " " + Fmt2(new Plain()) + " " + Fmt2(new Fmt { X = 3 }) + " " + Fmt2(2.5) + " " + Fmt2((int?)4));
        Console.WriteLine($"interp {5} {Color.Green} {new Fmt { X = 9 }} {1.5} {'c'} {true} {new Plain { X = 4 }.X}");
        return 0;
    }
}
