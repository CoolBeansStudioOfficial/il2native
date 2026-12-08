// Calls evaluated at compile time (Reach/PureCalls.cs): the runtime's tests of an instantiation (Generics.IsNullable<T>,
// IsEnum<T>, Implements<T>) fold to the value lowering gives them, so the branches they guard go. The runtime's generic
// code (boxing, equality, Nullable) asks them for each T.
// IL2NATIVE_GENERICS_FOLD_BREAK=1 (the rule broken: IsNullable<T> folded as whether T is a value type) sends every
// value type down the Nullable paths: the module no longer runs as .NET does.
using System;
using System.Collections.Generic;

// (a struct that is neither IEquatable nor IComparable: the comparers' factories ask IsNullable<T> for it)
struct Pt { public int X; public Pt(int x) => X = x; public override string ToString() => "pt" + X; }

static class P
{
    static string Show<T>(T v) => v is null ? "null" : v.ToString()!;

    static void Main(string[] args)
    {
        int? none = args.Length > 0 ? 1 : null;
        int? some = 5 + args.Length;
        Console.WriteLine("show " + Show(none) + " " + Show(some) + " " + Show(7 + args.Length) + " " + Show(DayOfWeek.Friday));
        Console.WriteLine("eq " + EqualityComparer<int?>.Default.Equals(none, null) + " " + EqualityComparer<int>.Default.Equals(3, 3 + args.Length));
        var list = new List<int?> { 1, null, 3 };
        Console.WriteLine("list " + list.IndexOf(null) + " " + list.Contains(3) + " " + new List<long> { 4, 5 }.IndexOf(5));
        var pts = new List<Pt> { new(1), new(2 + args.Length) };
        Console.WriteLine("pt " + pts.IndexOf(new Pt(2)) + " " + EqualityComparer<Pt>.Default.Equals(pts[0], new Pt(1)) + " " + EqualityComparer<Pt>.Default.GetType().Name);
        object boxed = some;
        Console.WriteLine("box " + boxed.GetType().Name + " " + (boxed is int));
    }
}
