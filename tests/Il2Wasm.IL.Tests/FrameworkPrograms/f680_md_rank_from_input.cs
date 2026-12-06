// An array rank the compiler cannot know (shift 4 piece C, design-lead-4's ruling on md templates): the program computes the rank at run time and
// calls Type.MakeArrayType(rank), Array.CreateInstance(Type, int[]) with a lengths array of that size and Array.CreateInstanceFromArrayType, of a
// class it names only by a string, with shared code active; then rank 5 of it: its name, rank, lengths, bounds, element access, castability and
// .NET's errors for ranks 0 and 33 reached the same way. (A TypeLoadException's message names the element's assembly, whose name the oracle's
// build changes: the message is printed up to it.)
using System;

public sealed class Pear { public int N; public override string ToString() => "pear" + N; }
public sealed class Box<T> { public T? Value; }

static class Program
{
    static void Show(Array a)
    {
        var s = a.GetType() + " rank " + a.Rank + " length " + a.Length + " :";
        for (int d = 0; d < a.Rank; d++) s += " [" + a.GetLowerBound(d) + ".." + a.GetUpperBound(d) + "]x" + a.GetLength(d);
        Console.WriteLine(s);
    }

    static void Try(string what, Func<object> f)
    {
        try { Console.WriteLine(what + ": " + f()); }
        catch (Exception e)
        {
            int cut = e.Message.IndexOf(" from assembly", StringComparison.Ordinal);
            Console.WriteLine(what + ": " + e.GetType().Name + ": " + (cut < 0 ? e.Message : e.Message.Substring(0, cut)));
        }
    }

    static Array Make(Type t, int rank)
    {
        var lengths = new int[rank];
        for (int d = 0; d < rank; d++) lengths[d] = 1 + d % 3;
        return Array.CreateInstance(t, lengths);
    }

    static void Main(string[] args)
    {
        GC.KeepAlive(new Type[] { typeof(Pear) });
        var t = Type.GetType("Pe" + new string('a', 1 + args.Length) + "r")!;
        Console.WriteLine(Activator.CreateInstance(typeof(Box<>).MakeGenericType(t))!.GetType());
        // (the rank from the input: the length of a string the program builds)
        int rank = ("ab" + new string('c', 3 + args.Length)).Length;

        var at = t.MakeArrayType(rank);
        Console.WriteLine(at + " " + at.GetArrayRank() + " " + at.IsArray + " " + at.GetElementType());
        var a = Make(t, rank);
        Show(a);
        Console.WriteLine(a.GetType() == at);
        var idx = new int[rank];
        idx[rank - 1] = 1; idx[2] = 2;
        a.SetValue(new Pear { N = 7 }, idx);
        Console.WriteLine(a.GetValue(idx) + " " + (a.GetValue(new int[rank]) ?? "null"));
        Console.WriteLine(at.IsInstanceOfType(a) + " " + (a is object[,,,,]) + " " + typeof(object).MakeArrayType(rank).IsInstanceOfType(a));
        var b = Array.CreateInstanceFromArrayType(at, new int[] { 2, 1, 1, 1, 2 });
        Show(b);
        var c = (Array)a.Clone();
        Console.WriteLine(c.GetType() + " " + c.GetValue(idx));
        Try("index out of range", () => a.GetValue(new int[] { 0, 0, 0, 0, 3 }));
        Try("wrong rank index", () => a.GetValue(0, 0));
        // (other ranks the same way, made at run time)
        for (int r = rank - 4; r <= rank + 3; r += 2) Show(Make(t, r));
        Try("rank 0", () => t.MakeArrayType(rank - 5));
        Try("rank 33", () => t.MakeArrayType(rank + 28));
        Try("lengths 0", () => Make(t, rank - 5));
        Try("lengths 33", () => Make(t, rank + 28));
    }
}
