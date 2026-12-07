// Multi-dimensional arrays of value types made at run time (work/shift-4-md-values: made over the universal md templates; STATUS 13's
// cases for testing): Array.CreateInstance, MakeArrayType(rank), Array.CreateInstanceFromArrayType and Type.GetType("Pt[,]") of a struct
// with references, a numbers-only struct, an enum and double, at ranks 1 (lower bounds), 2, 3 and a computed rank; names, bounds,
// GetValue/SetValue and .NET's errors; Copy within and between arrays, a T[*] into a vector and back, Clear and Clone.
using System;

public struct Pt { public int X; public string? Tag; public override string ToString() => X + ":" + (Tag ?? "-"); }
public struct Num { public int A; public long B; public override string ToString() => A + "/" + B; }
public enum Hue : short { Red = 1, Green = 2, Blue = 3 }

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());

    static void Show(string what, Array a)
    {
        var t = a.GetType();
        string dims = "";
        for (int d = 0; d < a.Rank; d++) dims += "[" + a.GetLowerBound(d) + ".." + a.GetUpperBound(d) + "]";
        Console.WriteLine(what + " " + t.Name + " rank " + a.Rank + " len " + a.Length + " " + dims + " elem " + t.GetElementType()!.Name);
    }

    static void Try(string what, Action f)
    {
        try { f(); Console.WriteLine(what + " ok"); }
        catch (Exception e) { Console.WriteLine(what + " " + e.GetType().Name); }
    }

    static object Value(Type t, int k) =>
        t == typeof(Pt) ? new Pt { X = k, Tag = "t" + k } :
        t == typeof(Num) ? new Num { A = k, B = k * 10L } :
        t == typeof(Hue) ? (Hue)(1 + k % 3) :
        (object)(k + 0.5);

    static void Rank2(Type t)
    {
        var a = Array.CreateInstance(t, 2, 3);
        Show("create", a);
        a.SetValue(Value(t, 7), 1, 2);
        a.SetValue(Value(t, 4), 0, 1);
        Console.WriteLine("get " + a.GetValue(1, 2) + " " + a.GetValue(0, 1) + " " + a.GetValue(0, 0));
        Try("index", () => a.GetValue(2, 0));
        Try("rank", () => a.GetValue(0));
        Try("type", () => a.SetValue("no", 0, 0));
        var c = (Array)a.Clone();
        c.SetValue(Value(t, 9), 0, 0);
        Console.WriteLine("clone " + c.GetValue(1, 2) + " " + c.GetValue(0, 0) + " orig " + a.GetValue(0, 0));
        Array.Copy(a, 1, a, 3, 2);
        Console.WriteLine("copy within " + a.GetValue(1, 0) + " " + a.GetValue(1, 1));
        var b = Array.CreateInstance(t, 3, 2);
        Array.Copy(a, b, 6);
        Console.WriteLine("copy between " + b.GetValue(2, 1) + " " + b.GetValue(0, 1));
        Array.Clear(a, 0, a.Length);
        Console.WriteLine("clear " + a.GetValue(1, 2));
    }

    static void Rank1Bounds(Type t)
    {
        var a = Array.CreateInstance(t, new[] { 3 }, new[] { 5 });
        Show("bounds", a);
        a.SetValue(Value(t, 2), 6);
        Console.WriteLine("get " + a.GetValue(6) + " " + a.GetValue(5));
        Try("below", () => a.GetValue(4));
        // a T[*] into a vector and back
        var v = Array.CreateInstance(t, 3);
        Array.Copy(a, a.GetLowerBound(0), v, 0, 3);
        Console.WriteLine("to vector " + v.GetValue(1) + " " + v.GetType().Name);
        v.SetValue(Value(t, 8), 2);
        Array.Copy(v, 0, a, 5, 3);
        Console.WriteLine("back " + a.GetValue(7));
    }

    static void Rank3(Type t)
    {
        var at = t.MakeArrayType(3);
        var a = Array.CreateInstanceFromArrayType(at, new[] { 2, 2, 2 });
        Show("rank3", a);
        a.SetValue(Value(t, 5), 1, 0, 1);
        Console.WriteLine("get " + a.GetValue(1, 0, 1) + " " + (at == a.GetType()));
    }

    static void Computed(Type t, int rank)
    {
        var lens = new int[rank];
        for (int i = 0; i < rank; i++) lens[i] = i + 1;
        var a = Array.CreateInstance(t, lens);
        Show("computed", a);
        var idx = new int[rank];
        for (int i = 0; i < rank; i++) idx[i] = i;
        a.SetValue(Value(t, 3), idx);
        Console.WriteLine("get " + a.GetValue(idx));
    }

    static void Main()
    {
        foreach (var t in new[] { Type.GetType(Name("Pt"))!, Type.GetType(Name("Num"))!, Type.GetType(Name("Hue"))!, typeof(double) })
        {
            Console.WriteLine("== " + t.Name);
            Rank2(t);
            Rank1Bounds(t);
            Rank3(t);
            Computed(t, 1 + t.Name.Length % 3);
        }
        var byName = Type.GetType(Name("Pt[,]"))!;
        Console.WriteLine("by name " + byName.Name + " " + byName.GetArrayRank() + " " + (byName == typeof(Pt).MakeArrayType(2)));
        var m = Array.CreateInstanceFromArrayType(byName, 2, 2);
        m.SetValue(new Pt { X = 1, Tag = "n" }, 1, 1);
        Console.WriteLine("made " + m.GetValue(1, 1) + " " + m.GetType().FullName);
        Try("not array", () => Array.CreateInstanceFromArrayType(typeof(Pt), 1));
        Try("negative", () => Array.CreateInstance(typeof(Num), 2, -1));
        Try("rank mismatch", () => Array.CreateInstanceFromArrayType(byName, 2));
    }
}
