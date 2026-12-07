// E4b: typeof(T) is the type's preallocated RuntimeType (Lower/RtPrealloc.cs), and every other way to the same type (GetType,
// a RuntimeTypeHandle, MakeGenericType, an array's element type, an attribute's Type argument) must give that same object,
// whichever comes first: GetType before typeof here, typeof before GetType there.
// typeof-no-call: Program.Main, Program.TypeofFirst
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

[AttributeUsage(AttributeTargets.Class)]
sealed class TagAttribute(Type t) : Attribute { public Type T = t; }

[Tag(typeof(Program))]
class Marked { }
class Leaf { }
struct Point { public int X; }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static object Make(int k) => k switch { 0 => new Leaf(), 1 => new Point(), 2 => new List<int>(), _ => new int[1] };

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type ByHandle(RuntimeTypeHandle h) => Type.GetTypeFromHandle(h)!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string TypeofFirst()
    {
        var a = typeof(Leaf);
        var b = Make(0).GetType();
        return (ReferenceEquals(a, b) ? "same" : "DIFFERENT") + " " + a.Name;
    }

    static void Main()
    {
        // (GetType first: FromId makes the table's entry, which must be the data object typeof gives)
        var g1 = Make(1).GetType();
        Console.WriteLine("point: " + ReferenceEquals(g1, typeof(Point)) + " " + (g1 == typeof(Point)));
        Console.WriteLine("leaf: " + TypeofFirst());
        var g2 = Make(2).GetType();
        Console.WriteLine("list: " + ReferenceEquals(g2, typeof(List<int>)) + " " + ReferenceEquals(typeof(List<>).MakeGenericType(typeof(int)), typeof(List<int>)));
        var g3 = Make(3).GetType();
        Console.WriteLine("array: " + ReferenceEquals(g3, typeof(int[])) + " " + ReferenceEquals(g3.GetElementType(), typeof(int)) + " " + ReferenceEquals(typeof(int).MakeArrayType(), typeof(int[])));
        Console.WriteLine("handle: " + ReferenceEquals(ByHandle(typeof(Leaf).TypeHandle), typeof(Leaf)) + " " + ReferenceEquals(Type.GetTypeFromHandle(Make(0).GetType().TypeHandle), typeof(Leaf)));
        var tag = (TagAttribute)Attribute.GetCustomAttribute(typeof(Marked), typeof(TagAttribute))!;
        Console.WriteLine("attribute: " + ReferenceEquals(tag.T, typeof(Program)));
        Console.WriteLine("generic arg: " + ReferenceEquals(typeof(List<int>).GetGenericArguments()[0], typeof(int)) + " " + ReferenceEquals(typeof(List<int>).GetGenericTypeDefinition(), typeof(List<>)));
        Console.WriteLine("base: " + ReferenceEquals(typeof(Leaf).BaseType, typeof(object)) + " " + ReferenceEquals(typeof(Point).BaseType, typeof(ValueType)));
        Console.WriteLine("twice: " + ReferenceEquals(typeof(Leaf), typeof(Leaf)) + " " + ReferenceEquals(typeof(void), typeof(void)));
    }
}
