// A generic method whose instances differ in many places (docs/design/SHIFT-4.md 2.4, piece D): the type ids, statics and siblings of
// a dozen generic types over T, more than ShareConstants' old limit of 24 hidden parameters, shared over five reference types; an
// exception from inside the shared body names its frame and line as .NET does.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

public sealed class P { public int V; public override string ToString() => "P" + V; }
public sealed class Q { public int V; public override string ToString() => "Q" + V; }
public sealed class R { public int V; public override string ToString() => "R" + V; }
public sealed class S { public int V; public override string ToString() => "S" + V; }
public sealed class U { public int V; public override string ToString() => "U" + V; }

static class Program
{
    static string Lines(string trace)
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
    static string Many<T>(Func<int, T> mk, Func<T, int> key, bool fail) where T : class
    {
        var list = new List<T>(); for (int i = 0; i < 8; i++) list.Add(mk(i * 3 % 8));
        var set = new HashSet<T>(list);
        var dict = list.ToDictionary(key);
        var sorted = new SortedDictionary<int, T>(dict);
        var stack = new Stack<T>(list); var queue = new Queue<T>(list);
        var linked = new LinkedList<T>(list);
        var lookup = list.ToLookup(x => key(x) % 3);
        var arr = list.OrderBy(key).ToArray();
        Array.Reverse(arr);
        var groups = list.GroupBy(x => key(x) % 2).Select(g => g.Key + ":" + g.Count());
        var first = list.FirstOrDefault(x => key(x) > 5);
        var pairs = list.Zip(arr, (x, y) => key(x) + key(y)).Sum();
        if (fail) throw new InvalidOperationException(typeof(T).Name + " " + stack.Peek());
        return string.Join(",", arr.Select(x => x.ToString())) + " " + set.Count + " " + sorted.First().Value + " " + queue.Peek() + " "
            + linked.Last!.Value + " " + lookup[1].Count() + " " + string.Join("|", groups) + " " + first + " " + pairs;
    }

    static void Main()
    {
        Console.WriteLine(Many(i => new P { V = i }, x => x.V, false));
        Console.WriteLine(Many(i => new Q { V = i }, x => x.V, false));
        Console.WriteLine(Many(i => new R { V = i }, x => x.V, false));
        Console.WriteLine(Many(i => new S { V = i }, x => x.V, false));
        try { Console.WriteLine(Many(i => new U { V = i }, x => x.V, true)); }
        catch (InvalidOperationException e) { Console.WriteLine(e.Message); Console.Write(Lines(e.StackTrace)); }
        try { Console.WriteLine(Many(i => new Q { V = i }, x => x.V, true)); }
        catch (InvalidOperationException e) { Console.WriteLine(e.Message); Console.Write(Lines(e.StackTrace)); }
    }
}
