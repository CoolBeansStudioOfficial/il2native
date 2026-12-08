// RuntimeHelpers.IsReferenceOrContainsReferences<T>() and IsBitwiseEquatable<T>() folded at import for the instantiation
// (Importer.GenericTypeQuery, IL2NATIVE_NO_TYPE_QUERY_FOLD=1 to leave them to lowering): a span over a pointer of a type
// with references still throws .NET's ArgumentException, one without references does not; the equality paths
// IsBitwiseEquatable picks give the same answers.
using System;
using System.Runtime.CompilerServices;

struct Plain { public int X; public long Y; }
struct WithRef { public int X; public string S; }

static unsafe class Program
{
    static void Show(string what, Action a)
    {
        try { a(); Console.WriteLine(what + ": ok"); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().FullName + ": " + e.Message); }
    }

    static void Main()
    {
        int* p = stackalloc int[4];
        Show("span of int", () => { var s = new Span<int>(p, 4); s[1] = 7; Console.WriteLine(s[1]); });
        Show("span of Plain", () => { var s = new Span<Plain>(p, 1); Console.WriteLine(s.Length); });
        Show("span of WithRef", () => { var s = new Span<WithRef>(p, 1); Console.WriteLine(s.Length); });
        Show("span of string", () => { var s = new ReadOnlySpan<string>(p, 1); Console.WriteLine(s.Length); });
        Console.WriteLine(RuntimeHelpers.IsReferenceOrContainsReferences<int>() + " " + RuntimeHelpers.IsReferenceOrContainsReferences<Plain>()
            + " " + RuntimeHelpers.IsReferenceOrContainsReferences<WithRef>() + " " + RuntimeHelpers.IsReferenceOrContainsReferences<string>());
        Console.WriteLine(new[] { 1.0, double.NaN }.AsSpan().SequenceEqual(new[] { 1.0, double.NaN }) + " " + new[] { -0.0 }.AsSpan().IndexOf(0.0)
            + " " + new[] { 1, 2, 3 }.AsSpan().IndexOf(3) + " " + "abc".AsSpan().SequenceEqual("abc"));
    }
}
