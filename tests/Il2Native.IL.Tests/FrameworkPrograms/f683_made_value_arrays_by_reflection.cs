// Array.CreateInstance of the program's value types it makes no array of (shift 4 piece C step 2; lead 2026-12-06 215441), with no generic code
// of its own over them: made vectors over the universal array. GetValue / SetValue (a box of the element type, null clears, the wrong type and
// an index outside the bounds throw as .NET's), Clone, Array.Copy between two made arrays of a type and within one, Array.Clear, Array.IndexOf,
// the non-generic IList over the array, the array's name, element type and assignability, a made array of a made array type (Pt[][]), and
// Array.Copy into an array of another value type (ArrayTypeMismatchException).
using System;
using System.Collections;

public sealed class Node { public static int Finalized; public int Id; ~Node() { Finalized++; } public override string ToString() => "n" + Id; }
public struct Pt : IEquatable<Pt> { public int X; public Node? Tag; public bool Equals(Pt o) => X == o.X; public override bool Equals(object? o) => o is Pt p && Equals(p); public override int GetHashCode() => X; public override string ToString() => X + ":" + (Tag?.ToString() ?? "-"); }
public enum Color : short { Red, Green, Blue }
public struct Wide { public double D; public Color C; public long L; public override string ToString() => D + "|" + C + "|" + L; }

static class Program
{
    static string Try(Func<object?> f) { try { return (f() ?? "null").ToString()!; } catch (Exception e) { return e.GetType().Name + ": " + e.Message; } }

    static void Show(Array a) { var s = a.GetType() + " ["; for (int i = 0; i < a.Length; i++) s += (i > 0 ? " " : "") + a.GetValue(i); Console.WriteLine(s + "]"); }

    static void Run(string n, Func<int, object> make)
    {
        var t = Type.GetType(n)!;
        var a = Array.CreateInstance(t, 5);
        Console.WriteLine(a.GetType() + " " + a.GetType().GetElementType() + " sz " + a.GetType().IsSZArray + " " + (a.GetType() == t.MakeArrayType()) + " " + a.GetValue(0));
        for (int i = 0; i < 5; i++) a.SetValue(make(i), i);
        Show(a);
        Console.WriteLine("  " + Try(() => { a.SetValue("s", 0); return "ok"; }) + " | " + Try(() => a.GetValue(5)) + " | " + Try(() => { a.SetValue(make(9), -1); return "ok"; }));
        a.SetValue(null, 4);
        var c = (Array)a.Clone();
        Array.Copy(a, 0, a, 1, 3);
        Show(a);
        Array.Copy(c, 2, a, 0, 2);
        Array.Clear(a, 3, 1);
        Show(a);
        Console.WriteLine("  clone " + c.GetValue(2) + " index of " + Array.IndexOf(a, make(2)) + " " + Array.IndexOf(a, make(7)));
        var l = (IList)a;
        l[2] = make(8);
        Console.WriteLine("  ilist " + l.Count + " " + l[2] + " " + l.Contains(make(8)) + " " + Try(() => { l.Add(make(1)); return "ok"; }));
        var jag = Array.CreateInstance(a.GetType(), 2);
        jag.SetValue(a, 1);
        Console.WriteLine("  " + jag.GetType() + " " + ((Array)jag.GetValue(1)!).GetValue(2) + " " + (jag.GetValue(0) ?? "null"));
    }

    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Pt), typeof(Color), typeof(Wide) });
        Run("Pt", i => new Pt { X = i, Tag = new Node { Id = i } });
        Run("Color", i => (Color)(i % 3));
        Run("Wide", i => new Wide { D = i / 2.0, C = (Color)(i % 3), L = -i * 1000000000L });
        var p = Array.CreateInstance(Type.GetType("Pt")!, 2);
        var w = Array.CreateInstance(Type.GetType("Wide")!, 2);
        Console.WriteLine("Pt into Wide: " + Try(() => { Array.Copy(p, w, 2); return "ok"; }));
        Console.WriteLine("is object[] " + (p is object[]) + " " + typeof(Array).IsAssignableFrom(p.GetType()));
        p = null!;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("finalized " + Node.Finalized);
    }
}
