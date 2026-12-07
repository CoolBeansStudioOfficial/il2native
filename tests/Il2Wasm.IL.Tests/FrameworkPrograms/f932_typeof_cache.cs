// E4b: a preallocated RuntimeType's cache field (MakeCache: an object published by CAS into the data object) and the members
// reflection reads through it, by typeof and by GetType, in either order: the data object is writable as any object.
// typeof-no-call: Program.Main
using System;
using System.Runtime.CompilerServices;

namespace Shapes
{
    public interface IShape { double Area(); }
    public sealed class Square(double s) : IShape { public double Side = s; public double Area() => Side * Side; }
    public enum Kind : byte { Flat = 1, Round = 2 }
    public static class Outer { public sealed class Inner { } }
}

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static object Make(int k) => k == 0 ? new Shapes.Square(2) : Shapes.Kind.Round;

    static void Show(Type t) =>
        Console.WriteLine($"{t.Name} | {t.FullName} | {t.Namespace} | class {t.IsClass} value {t.IsValueType} enum {t.IsEnum} sealed {t.IsSealed} iface {t.IsInterface} nested {t.IsNested} | {Type.GetTypeCode(t)}");

    static void Main()
    {
        Show(Make(0).GetType());
        Show(typeof(Shapes.Square));
        Show(typeof(Shapes.Kind));
        Show(Make(1).GetType());
        Show(typeof(Shapes.IShape));
        Show(typeof(Shapes.Outer.Inner));
        Show(typeof(int));
        Show(typeof(string));
        Console.WriteLine("underlying: " + ReferenceEquals(Enum.GetUnderlyingType(typeof(Shapes.Kind)), typeof(byte)));
        Console.WriteLine("assignable: " + typeof(Shapes.IShape).IsAssignableFrom(typeof(Shapes.Square)) + " " + typeof(Shapes.Square).IsInstanceOfType(Make(0)));
        Console.WriteLine("declaring: " + ReferenceEquals(typeof(Shapes.Outer.Inner).DeclaringType, typeof(Shapes.Outer)));
        Console.WriteLine("enum names: " + string.Join(",", Enum.GetNames(typeof(Shapes.Kind))) + " " + Make(1));
        Console.WriteLine("activator: " + ((Shapes.IShape)Activator.CreateInstance(typeof(Shapes.Square), 3.0)!).Area());
    }
}
