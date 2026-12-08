// Copies, clones and casts of arrays made at run time (shift 4 piece C, docs/design/SHIFT-4.md 2.3): Array.Copy between made arrays and program
// arrays (vectors and md), the errors .NET gives (rank mismatch, element types that do not fit, a store that does not fit in a covariant array),
// Array.IndexOf / Reverse / Clear on made vectors, Type.IsAssignableFrom between array types, and the integral castability (int[] as uint[],
// bool[] as byte[], char[] as ushort[], an enum's array as its underlying type's).
using System;

public class Fruit { public string Name = ""; public override string ToString() => Name; }
public sealed class Apple : Fruit { }
public sealed class Rock { }
public enum Tint : int { Red, Green }
public sealed class Box<T> { public T? Value; }

static class Program
{
    static void Try(string what, Func<object?> f)
    {
        try { var r = f(); Console.WriteLine(what + ": " + (r ?? "null")); }
        catch (Exception e) { Console.WriteLine(what + ": " + e.GetType().Name + ": " + e.Message); }
    }

    static void Main(string[] args)
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Rock) });
        var apple = Type.GetType("App" + new string('l', 1 + args.Length) + "e")!;
        var rock = Type.GetType("Ro" + new string('c', 1 + args.Length) + "k")!;
        Console.WriteLine(Activator.CreateInstance(typeof(Box<>).MakeGenericType(apple))!.GetType());

        var v = Array.CreateInstance(apple, 4);
        for (int i = 0; i < 4; i++) v.SetValue(new Apple { Name = "a" + i }, i);
        var fruits = new Fruit[4];
        Array.Copy(v, fruits, 4);
        Console.WriteLine(string.Join(",", (object[])fruits));
        var back = Array.CreateInstance(apple, 4);
        Array.Copy(fruits, 1, back, 0, 3);
        Console.WriteLine(back.GetValue(0) + " " + (back.GetValue(3) ?? "null"));
        Try("copy Rock[] into made Apple[]", () => { Array.Copy(new object[] { new Rock() }, back, 1); return "copied"; });
        Try("copy made Apple[] into Rock[]", () => { Array.Copy(v, Array.CreateInstance(rock, 4), 4); return "copied"; });
        Try("store a Fruit into made Apple[] as Fruit[]", () => { ((Fruit[])v)[0] = new Fruit(); return "stored"; });
        Console.WriteLine(Array.IndexOf((object[])v, v.GetValue(2)) + " " + Array.IndexOf((object[])v, new Apple()));
        Array.Reverse(v);
        Console.WriteLine(v.GetValue(0) + " " + v.GetValue(3));
        Array.Clear(v, 1, 2);
        Console.WriteLine((v.GetValue(1) ?? "null") + " " + v.GetValue(3));

        var m = Array.CreateInstance(apple, 2, 2);
        m.SetValue(new Apple { Name = "m11" }, 1, 1);
        var m2 = Array.CreateInstance(apple, 2, 2);
        Array.Copy(m, m2, 4);
        Console.WriteLine(m2.GetValue(1, 1) + " " + (m2.GetValue(0, 0) ?? "null"));
        var mf = new Fruit[2, 2];
        Array.Copy(m, mf, 4);
        Console.WriteLine(mf[1, 1]);
        Try("copy rank 2 into a vector", () => { Array.Copy(m, new Fruit[4], 4); return "copied"; });
        Try("copy rank 2 into rank 3", () => { Array.Copy(m, Array.CreateInstance(apple, 1, 2, 2), 4); return "copied"; });
        Try("GetValue(1) on rank 2", () => m.GetValue(1));
        Try("SetValue(x, 0, 0, 0) on rank 2", () => { m.SetValue(null, 0, 0, 0); return "set"; });
        Try("GetValue(0, 0) on a vector", () => v.GetValue(0, 0));
        Try("store a Rock into made Apple[,]", () => { m.SetValue(new Rock(), 0, 0); return "set"; });

        // (castability)
        var at = apple.MakeArrayType();
        Console.WriteLine(typeof(Fruit[]).IsAssignableFrom(at) + " " + at.IsAssignableFrom(typeof(Fruit[])) + " " + typeof(object[]).IsAssignableFrom(at));
        Console.WriteLine(typeof(Fruit[,]).IsAssignableFrom(apple.MakeArrayType(2)) + " " + typeof(Fruit[]).IsAssignableFrom(apple.MakeArrayType(1)) + " " + typeof(Array).IsAssignableFrom(apple.MakeArrayType(3)));
        Console.WriteLine(typeof(uint[]).IsAssignableFrom(typeof(int[])) + " " + typeof(byte[]).IsAssignableFrom(typeof(bool[])) + " " + typeof(ushort[]).IsAssignableFrom(typeof(char[])));
        Console.WriteLine(typeof(int[]).IsAssignableFrom(typeof(Tint[])) + " " + typeof(long[]).IsAssignableFrom(typeof(int[])) + " " + typeof(float[]).IsAssignableFrom(typeof(int[])) + " " + typeof(object[]).IsAssignableFrom(typeof(int[])));
        object ints = new int[] { -1 };
        Console.WriteLine((ints is uint[] u ? u[0].ToString() : "no") + " " + (ints is Tint[] ? "Tint[]" : "no") + " " + (ints is long[] ? "long[]" : "no"));
        object bools = new bool[] { true };
        Console.WriteLine((bools is byte[] b ? b[0].ToString() : "no") + " " + (bools is sbyte[] ? "sbyte[]" : "no"));
    }
}
