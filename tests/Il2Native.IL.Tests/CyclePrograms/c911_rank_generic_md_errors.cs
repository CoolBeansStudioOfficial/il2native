// live: 0
// The rank-generic template case's error paths are each template's: made md arrays of a computed rank and of fixed ranks,
// a store of the wrong type (InvalidCastException from SetValue, ArrayTypeMismatchException through a covariant view), an index out of range, a
// copy between ranks (RankException), a copy into a made array of another element (ArrayTypeMismatchException), a copy past the end
// (ArgumentException), Clear past the end (IndexOutOfRangeException); each exception's type and message as in .NET. The arrays hold nodes in cycles.
// IL2NATIVE_RANK_GENERIC_BREAK=1 (every template given the first template's rank) breaks them.
using System;

public class Fruit { public object? Back; public override string ToString() => GetType().Name; }
public sealed class Apple : Fruit { }
public sealed class Rock { }

static class Program
{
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
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Rock) });
        var apple = Type.GetType("Ap" + new string('p', 1 + args.Length) + "le")!;
        var fruit = Type.GetType("Fru" + "it".Substring(args.Length))!;
        int rank = 3 + args.Length;
        var a = Array.CreateInstance(apple, new int[] { 2, 2, 2 });
        var f = Array.CreateInstance(fruit, new int[] { 2, 2, 2 });
        var two = Array.CreateInstance(apple, new int[] { 2, 2 });
        var r = Array.CreateInstance(typeof(Rock), new int[rank]);
        for (int i = 0; i < 2; i++) { var x = new Apple(); x.Back = a; a.SetValue(x, i, 1, 0); }
        Console.WriteLine(a.GetType() + " " + f.GetType() + " " + two.GetType() + " " + r.GetType());
        Try("SetValue a Rock", () => a.SetValue(new Rock(), 0, 0, 0));
        Try("SetValue a Fruit", () => a.SetValue(new Fruit(), 0, 0, 0));
        Try("store through object[,,]", () => { var o = (object[,,])a; o[1, 1, 1] = "s"; });
        Try("index out of range", () => a.GetValue(0, 2, 0));
        Try("wrong number of indices", () => a.GetValue(0, 0));
        Try("copy rank 3 into rank 2", () => Array.Copy(a, two, 2));
        Try("copy Apple into Rock", () => Array.Copy(a, r, 2));
        Try("copy Apple into Fruit", () => Array.Copy(a, f, 8));
        Try("copy Fruit into Apple", () => Array.Copy(f, a, 8));
        Try("copy past the end", () => Array.Copy(a, f, 9));
        Try("clear past the end", () => Array.Clear(a, 4, 5));
        Try("clear negative", () => Array.Clear(a, -1, 1));
        Console.WriteLine(f.GetValue(0, 1, 0) + " " + (f.GetValue(1, 1, 0)?.ToString() ?? "null") + " " + a.GetValue(1, 1, 0));
        a = null!; f = null!;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("done");
    }
}
