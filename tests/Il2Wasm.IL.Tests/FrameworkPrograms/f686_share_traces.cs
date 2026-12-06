// The frames of shared exact instances (docs/design/SHIFT-4.md 2.4, piece D): instances of a generic class and of a generic method
// over several reference types share one body, and an exception thrown inside it, and Environment.StackTrace taken there, name the
// frames as .NET does (a generic type's method without its arguments, a generic method with its parameters: Run[T]), with the
// lines of the shared body. Only the program's frames are printed (the library's below Main differ between hosts).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

public sealed class A { public int V; } public sealed class B { public int V; } public sealed class C { public int V; }

public sealed class Repo<T> where T : class
{
    readonly List<T> _items = new();
    public void Add(T x) => _items.Add(x);
    [MethodImpl(MethodImplOptions.NoInlining)]
    public T Get(int i)
    {
        if (i >= _items.Count) throw new ArgumentOutOfRangeException(nameof(i), typeof(T).Name + " has " + _items.Count);
        return _items[i];
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    public string Where() => Program.Frames(Environment.StackTrace);
}

static class Program
{
    public static string Frames(string trace)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var raw in (trace ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (!line.StartsWith("at ") || line.StartsWith("at System.")) continue;
            int at = line.IndexOf(" in ");
            int ln = line.LastIndexOf(":line ");
            if (at >= 0 && ln > at) line = line.Substring(0, at) + " :" + line.Substring(ln + 1);
            sb.Append(line).Append('\n');
            if (line.StartsWith("at Program.Main()")) break; // (the oracle's host below)
        }
        return sb.ToString();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Run<T>(Repo<T> r, int i) where T : class
    {
        r.Get(0);
        return r.Get(i) == null ? 0 : 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Try<T>(Repo<T> r, int i) where T : class
    {
        try { Console.WriteLine(Run(r, i)); }
        catch (ArgumentOutOfRangeException e) { Console.WriteLine(e.Message); Console.Write(Frames(e.StackTrace)); }
        Console.Write(r.Where());
    }

    static void Main()
    {
        var a = new Repo<A>(); a.Add(new A { V = 1 });
        var b = new Repo<B>(); b.Add(new B { V = 2 }); b.Add(new B { V = 3 });
        var c = new Repo<C>(); c.Add(new C { V = 4 });
        Try(a, 0); Try(a, 1);
        Try(b, 1); Try(b, 2);
        Try(c, 5);
    }
}
