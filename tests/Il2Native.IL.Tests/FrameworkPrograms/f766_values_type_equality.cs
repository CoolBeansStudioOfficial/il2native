// Type's == and != of two type objects the values know (Reach/Sccp.cs TypeEquality, IL2NATIVE_NO_TYPE_EQUALITY_FOLD): Pick is
// called only with typeof(A), through an argument, so its typeof(B) test is false and Boom is never marked (check 766); Either
// is called with both types, so both of its paths stay (its twin). A provider's GetFormat asked for one format type only, as
// NumberFormatInfo asks CultureInfo, and != of the same type. The output is .NET's.
// IL2NATIVE_TYPE_EQUALITY_FOLD_BREAK=1 (two known type objects always taken as two objects) takes Pick's wrong path.
using System;

class A { }
class B { public static string Boom() => "boom"; }
class C { public static string Other() => "other"; }
class D { public static string NotA(Type t) => "not A: " + t.Name; }

sealed class Provider : IFormatProvider
{
    public object? GetFormat(Type? t) => t == typeof(A) ? "format A" : t == typeof(C) ? C.Other() : null;
}

static class Program
{
    static string Pick(Type t)
    {
        if (t == typeof(A)) return "A";
        if (t == typeof(B)) return B.Boom();
        return "none";
    }

    static string Either(Type t) => t != typeof(A) ? D.NotA(t) : "A";

    static void Main()
    {
        Console.WriteLine(Pick(typeof(A)));
        Console.WriteLine(Either(typeof(A)));
        Console.WriteLine(Either(typeof(B)));
        IFormatProvider p = new Provider();
        Console.WriteLine(p.GetFormat(typeof(A)));
        Console.WriteLine(typeof(A) != typeof(A));
    }
}
