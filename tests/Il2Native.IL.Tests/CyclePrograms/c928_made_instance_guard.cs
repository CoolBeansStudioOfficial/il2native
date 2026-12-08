// live: 0
// The made-instance guard (STATUS 13, lead 003125, and the canonical struct templates IlContext.CanonShape): H<C> made over a class named by a
// string, whose methods make Thr2<T>, Thr2<List<T>>, Thr2<KeyValuePair<T,int>> and List<KeyValuePair<T,int>> and read a field or Count. Each gives
// .NET's answer (or PlatformNotSupportedException where no template serves the made instance), and nothing is left unreachable at exit
// (before the guard: a 0-byte block written past, the made id's byte in the object's count, "Thr2`1[T] count 4" at exit).
using System;
using System.Collections.Generic;

public sealed class C { public int V = 5; public override string ToString() => "C" + V; }
public sealed class Thr2<T> { public T F = default!; public int N = 4; public Thr2(T f) { F = f; } }
public interface IH { string A(); string B(); string Kv(); string ListKv(); }
public sealed class H<T> : IH where T : new()
{
    public string A() { var t = new Thr2<T>(new T()); return t.F + " " + t.N; }
    public string B() { var t = new Thr2<List<T>>(new List<T> { new T(), new T() }); return t.F.Count + " " + t.N; }
    public string Kv() { var t = new Thr2<KeyValuePair<T, int>>(new KeyValuePair<T, int>(new T(), 9)); return t.F.Key + " " + t.F.Value + " " + t.N; }
    public string ListKv() { var l = new List<KeyValuePair<T, int>> { new(new T(), 1), new(new T(), 2) }; l.Add(new(new T(), 3)); return l.Count + " " + l[2].Value; }
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static string Try(Func<string> f) { try { return f(); } catch (Exception e) { return e.GetType().Name; } }

    static void Main()
    {
        var c = Type.GetType("C")!;
        for (int i = 0; i < 3; i++)
        {
            var h = (IH)Activator.CreateInstance(typeof(H<>).MakeGenericType(c))!;
            Console.WriteLine("a " + Try(h.A) + " b " + Try(h.B) + " kv " + Try(h.Kv) + " listkv " + Try(h.ListKv));
        }
    }
}
