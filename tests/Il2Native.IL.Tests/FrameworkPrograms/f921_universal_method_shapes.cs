// Universal code over a struct named only by a string (STATUS 13, c909's shapes, method-level universal code work/shift-4-univ): List<T>'s
// IList.Add of a made List<Pt>, string interpolation of a T, Array.Empty<T>().Length, a nested M<T> of an exact owner calling M2<T>, each as .NET gives it.
// The refused shapes (a generic method of the template over its own argument, a method instantiation of two arguments, one built over T, a generic virtual call over T from universal code) give
// PlatformNotSupportedException, where .NET's own output is the value: hence the expected text.
// expect: list 2 3:a\n
// expect: interp <3:a> <Pair 7>\n
// expect: empty 0 0\n
// expect: nested 3:a|3:a\n
// expect: own PlatformNotSupportedException\n
// expect: two PlatformNotSupportedException\n
// expect: built PlatformNotSupportedException\n
// expect: gvm PlatformNotSupportedException\n
using System;
using System.Collections;
using System.Collections.Generic;

public struct Pt { public int X; public string? Tag; public override string ToString() => X + ":" + Tag; }
public struct Pair { public long A; public override string ToString() => "Pair " + A; }

public interface IOps { string Interp(object v); int Empty(); string Nested(object v); string Own(object v); string Two(object v); string Built(object v); string Gvm(object v); }
public interface IVisit { string Visit<U>(U u); }
public sealed class Visitor : IVisit { public string Visit<U>(U u) => "v:" + u; }

public static class Helpers
{
    public static string M<U>(U u) => M2<U>(u) + "|" + M2<U>(u);
    static string M2<U>(U u) => u!.ToString()!;
}

public sealed class Ops<T> : IOps
{
    public string Interp(object v) { T t = (T)v; return $"<{t}>"; }
    public int Empty() => Array.Empty<T>().Length;
    public string Nested(object v) => Helpers.M<T>((T)v);
    // (a generic method of the universal template over its own argument, holding a universal value: refused today)
    public string Own(object v) => M<T>((T)v);
    static string M<U>(U u) => M2<U>(u) + "|" + M2<U>(u);
    static string M2<U>(U u) => u!.ToString()!;
    public string Two(object v) => Pick<T, int>((T)v, 1);
    static string Pick<A, B>(A a, B b) => a + "," + b;
    public string Built(object v) => Wrap<KeyValuePair<T, int>>(new KeyValuePair<T, int>((T)v, 2));
    static string Wrap<W>(W w) => w!.ToString()!;
    static readonly IVisit s_visit = new Visitor();
    public string Gvm(object v) => s_visit.Visit<T>((T)v);
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());

    static string Try(Func<string> f)
    {
        try { return f(); } catch (Exception e) { return e.GetType().Name; }
    }

    static void Main()
    {
        var pt = Type.GetType(Name("Pt"))!;
        var pair = Type.GetType(Name("Pair"))!;
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(pt))!;
        list.Add(new Pt { X = 1, Tag = "z" });
        list.Add(new Pt { X = 3, Tag = "a" });
        Console.WriteLine("list " + list.Count + " " + list[1]);

        var v = new Pt { X = 3, Tag = "a" };
        var ops = (IOps)Activator.CreateInstance(typeof(Ops<>).MakeGenericType(pt))!;
        var opsPair = (IOps)Activator.CreateInstance(typeof(Ops<>).MakeGenericType(pair))!;
        Console.WriteLine("interp " + ops.Interp(v) + " " + opsPair.Interp(new Pair { A = 7 }));
        Console.WriteLine("empty " + ops.Empty() + " " + opsPair.Empty());
        Console.WriteLine("nested " + Try(() => ops.Nested(v)));
        Console.WriteLine("own " + Try(() => ops.Own(v)));
        Console.WriteLine("two " + Try(() => ops.Two(v)));
        Console.WriteLine("built " + Try(() => ops.Built(v)));
        Console.WriteLine("gvm " + Try(() => ops.Gvm(v)));
    }
}
