// An exception from the program's comparer inside shared library code (docs/design/SHIFT-4.md 2.4, piece D): List<T>.Sort over
// several reference types shares ArraySortHelper's body, and the comparer's exception comes out wrapped as .NET wraps it
// (InvalidOperationException, the comparer's exception its InnerException), with the throwing frame named as .NET names it.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

public sealed class A { public int V; } public sealed class B { public int V; } public sealed class C { public int V; }

static class Program
{
    static string Frames(string trace)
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
            if (line.StartsWith("at Program.Main()")) break;
        }
        return sb.ToString();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Compare<T>(T x, T y, Func<T, int> key, int poison)
    {
        int a = key(x), b = key(y);
        if (a == poison || b == poison) throw new ArgumentException("poison " + poison + " in " + typeof(T).Name);
        return a.CompareTo(b);
    }

    static void Sort<T>(Func<int, T> mk, Func<T, int> key, int poison)
    {
        var l = new List<T>(); for (int i = 0; i < 12; i++) l.Add(mk((i * 7) % 12));
        try { l.Sort((x, y) => Compare(x, y, key, poison)); Console.WriteLine(typeof(T).Name + " sorted " + key(l[0]) + ".." + key(l[^1])); }
        catch (InvalidOperationException e)
        {
            Console.WriteLine(e.GetType().Name + " / " + e.InnerException?.GetType().Name + ": " + e.InnerException?.Message);
            // (the top frame only: the lambda's frame below it is gone where .NET's JIT makes its call a tail call)
            Console.Write(Frames(e.InnerException?.StackTrace).Split('\n')[0] + "\n");
        }
    }

    static void Main()
    {
        Sort(i => new A { V = i }, x => x.V, -1);
        Sort(i => new B { V = i }, x => x.V, 5);
        Sort(i => new C { V = i }, x => x.V, 11);
        Sort(i => "s" + i.ToString("00"), x => int.Parse(x.Substring(1)), 3);
    }
}
