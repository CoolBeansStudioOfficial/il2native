// Arrays of rank above one and with lower bounds made by reflection: Array.CreateInstance of a class
// the program never writes an array of, ranks 2 and 3, Type.MakeArrayType(n), T[*] with a lower bound, lengths, bounds, GetValue / SetValue through
// the bounds, out-of-range indices and dimensions, and .NET's errors for bad arguments. The program also makes a generic instance at run time
// (shared code is active); f676 is the same without. (A TypeLoadException's message names the element's assembly, whose name the oracle's build
// changes: the message is printed up to it.) IL2NATIVE_MD_TEMPLATES_BREAK=1 (only the lowest rank's template made) and
// IL2NATIVE_RANK_GENERIC_BREAK=1 (every template given the first one's rank) break the higher ranks.
using System;

public sealed class Apple { public int N; public override string ToString() => "apple" + N; }
public sealed class Box<T> { public T? Value; }

static class Program
{
    static void Show(Array a)
    {
        var s = a.GetType() + " rank " + a.Rank + " length " + a.Length + " :";
        for (int d = 0; d < a.Rank; d++) s += " [" + a.GetLowerBound(d) + ".." + a.GetUpperBound(d) + "]x" + a.GetLength(d);
        Console.WriteLine(s);
    }

    static void Try(string what, Action f)
    {
        try { f(); Console.WriteLine(what + ": ok"); }
        catch (Exception e)
        {
            int cut = e.Message.IndexOf(" from assembly", StringComparison.Ordinal);
            Console.WriteLine(what + ": " + e.GetType().Name + ": " + (cut < 0 ? e.Message : e.Message.Substring(0, cut)));
        }
    }

    static void Main(string[] args)
    {
        GC.KeepAlive(new Type[] { typeof(Apple) });
        // (the element type from a name: the program names no Apple[,] anywhere)
        var t = Type.GetType("Ap" + new string('p', 1 + args.Length) + "le")!;
        Console.WriteLine(Activator.CreateInstance(typeof(Box<>).MakeGenericType(t))!.GetType());

        var a2 = Array.CreateInstance(t, 2, 3);
        Show(a2);
        for (int i = 0; i < 2; i++) for (int j = 0; j < 3; j++) a2.SetValue(new Apple { N = i * 10 + j }, i, j);
        Console.WriteLine(a2.GetValue(1, 2) + " " + a2.GetValue(0, 0));
        Console.WriteLine(a2 is object[,] ? "object[,]" : "not object[,]");
        var typed = (object[,])a2;
        Console.WriteLine(typed[1, 1]);
        Try("store a string into Apple[,]", () => typed[0, 0] = "pear");
        Try("GetValue(2, 0)", () => a2.GetValue(2, 0));
        Try("GetValue(0, -1)", () => a2.GetValue(0, -1));
        Try("GetLength(2)", () => a2.GetLength(2));
        Try("GetLowerBound(-1)", () => a2.GetLowerBound(-1));

        var a3 = Array.CreateInstance(t, new[] { 2, 2, 2 });
        Show(a3);
        a3.SetValue(new Apple { N = 7 }, 1, 0, 1);
        Console.WriteLine(a3.GetValue(1, 0, 1) + " " + (a3.GetValue(0, 0, 0) ?? "null"));
        int count = 0; foreach (var x in a3) if (x != null) count++;
        Console.WriteLine("non-null " + count);
        var c3 = (Array)a3.Clone();
        Show(c3);
        Console.WriteLine(c3.GetValue(1, 0, 1) + " same " + ReferenceEquals(c3.GetValue(1, 0, 1), a3.GetValue(1, 0, 1)));

        // (rank 5, from the int[] overload)
        var a5 = Array.CreateInstance(t, new[] { 2, 1, 2, 1, 2 });
        Show(a5);
        a5.SetValue(new Apple { N = 5 }, 1, 0, 1, 0, 1);
        Console.WriteLine(a5.GetValue(1, 0, 1, 0, 1) + " " + (a5.GetValue(0, 0, 0, 0, 0) ?? "null") + " " + (a5 is object[,,,,]));

        // (lower bounds)
        var b = Array.CreateInstance(t, new[] { 3, 2 }, new[] { 1, -5 });
        Show(b);
        b.SetValue(new Apple { N = 42 }, 3, -4);
        Console.WriteLine(b.GetValue(3, -4));
        Try("GetValue(0, -5) below the bound", () => b.GetValue(0, -5));
        Try("GetValue(4, -5) past the end", () => b.GetValue(4, -5));
        var star = Array.CreateInstance(t, new[] { 4 }, new[] { 10 });
        Show(star);
        star.SetValue(new Apple { N = 13 }, 13);
        Console.WriteLine(star.GetValue(13) + " " + (star is object[] ? "vector" : "not a vector"));
        Try("star GetValue(9)", () => star.GetValue(9));
        var zero = Array.CreateInstance(t, new[] { 4 }, new[] { 0 });
        Show(zero);

        // (MakeArrayType)
        Console.WriteLine(t.MakeArrayType() + " " + t.MakeArrayType(1) + " " + t.MakeArrayType(2) + " " + t.MakeArrayType(3));
        Console.WriteLine(t.MakeArrayType(2) == a2.GetType());
        Console.WriteLine(t.MakeArrayType(2).GetElementType() + " " + t.MakeArrayType(2).GetArrayRank() + " " + t.MakeArrayType(1).GetArrayRank());
        Try("MakeArrayType(0)", () => t.MakeArrayType(0));
        Try("MakeArrayType(33)", () => t.MakeArrayType(33));

        // (bad arguments, .NET's checks)
        Try("negative length", () => Array.CreateInstance(t, 2, -1));
        Try("negative length in int[]", () => Array.CreateInstance(t, new[] { 1, -2, 1 }));
        Try("lengths and bounds of two ranks", () => Array.CreateInstance(t, new[] { 1, 2 }, new[] { 0 }));
        Try("no lengths", () => Array.CreateInstance(t, new int[0]));
        Try("bound plus length past int.MaxValue", () => Array.CreateInstance(t, new[] { 10 }, new[] { int.MaxValue - 5 }));
        Try("rank 33", () => Array.CreateInstance(t, new int[33]));
    }
}
