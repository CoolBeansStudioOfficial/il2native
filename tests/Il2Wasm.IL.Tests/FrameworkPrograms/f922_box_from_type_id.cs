// A box made from a type id of a value type the program never boxes itself (B11d, work/shift-5-boxfromid; STATUS's B11d cases):
// Enum.ToObject of an enum and of a [Flags] byte enum, RuntimeHelpers.Box through a generic BoxOf<T>, Activator.CreateInstance of a struct
// with a string field, and an enum used only as an attribute argument read through GetCustomAttributesData. Each box's virtual calls,
// casts, Equals and GetHashCode answer as .NET's (before B11d the first virtual call trapped: no dispatch case).
using System;
using System.Reflection;
using System.Runtime.CompilerServices;

public enum Color { Red, Green, Blue }
[Flags] public enum Bits : byte { None = 0, A = 1, B = 2, C = 4 }
public enum Level { Low = 3, High = 9 }
public struct Tagged { public int N; public override string ToString() => "T" + N; }
public struct Named { public string? S; public int K; }

[AttributeUsage(AttributeTargets.Class)]
public sealed class LevelAttribute : Attribute { public LevelAttribute(Level l) { } }

[Level(Level.High)]
public sealed class Marked { }

static class Program
{
    static object BoxOf<T>(ref T v) => RuntimeHelpers.Box(ref Unsafe.As<T, byte>(ref v), typeof(T).TypeHandle)!;

    static void Main()
    {
        object c1 = Enum.ToObject(typeof(Color), 1), c2 = Enum.ToObject(typeof(Color), 1L);
        Console.WriteLine("color " + c1 + " " + c1.GetHashCode() + " " + (c1 is Color) + " " + (Color)c1 + " " + c1.Equals(c2) + " " + c1.GetType().Name);

        foreach (int v in new[] { 3, 7, 0 })
        {
            object b = Enum.ToObject(typeof(Bits), (byte)v);
            Bits u = (Bits)b;
            Console.WriteLine("bits " + b + " " + b.GetHashCode() + " " + b.Equals(Enum.ToObject(typeof(Bits), v)) + " " + u.HasFlag(Bits.B));
        }

        int i = 41;
        object bi = BoxOf(ref i);
        i = 99;
        Console.WriteLine("box int " + bi + " " + (int)bi);
        var t = new Tagged { N = 5 };
        object bt = BoxOf(ref t);
        Console.WriteLine("box struct " + bt + " " + ((Tagged)bt).N + " " + bt.Equals(new Tagged { N = 5 }));

        object n1 = Activator.CreateInstance(typeof(Named))!, n2 = Activator.CreateInstance(typeof(Named))!;
        Console.WriteLine("activator " + n1 + " " + (n1 is Named) + " " + n1.Equals(n2) + " " + (n1.GetHashCode() == n2.GetHashCode()) + " " + ((Named)n1).K);

        foreach (var d in typeof(Marked).GetCustomAttributesData())
        {
            if (d.AttributeType != typeof(LevelAttribute)) continue;
            var arg = d.ConstructorArguments[0];
            object a = Enum.ToObject(arg.ArgumentType, arg.Value!);
            Console.WriteLine("attribute " + arg.Value + " " + arg.ArgumentType.Name + " " + a + " " + a.GetType().Name + " " + a.GetHashCode() + " " + a.Equals(Enum.ToObject(arg.ArgumentType, 9)));
        }
    }
}
