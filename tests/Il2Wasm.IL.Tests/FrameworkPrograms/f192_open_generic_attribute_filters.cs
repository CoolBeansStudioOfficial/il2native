// An open generic attribute type as the filter of an attribute query (typeof(TagAttribute<>)) matches every constructed instance of it, on a type
// (inherited or not) and on an assembly, whether the attribute is queried by IsDefined, GetCustomAttribute or GetCustomAttributes.
using System;
using System.Reflection;

[assembly: Tag<short>(11)]
[assembly: Info<int>]
[assembly: AssemblyMarker]

public interface ITagInfo { int Value { get; } }

[AttributeUsage(AttributeTargets.All, Inherited = true, AllowMultiple = true)]
public class TagAttribute<T>(int value) : Attribute, ITagInfo { public int Value { get; } = value; }

public sealed class IntTagAttribute(int value) : TagAttribute<int>(value);

[AttributeUsage(AttributeTargets.All, Inherited = false)]
public sealed class InfoAttribute<T> : Attribute, ITagInfo { public int Value => 9; }

[AttributeUsage(AttributeTargets.All)]
public sealed class AssemblyMarkerAttribute : Attribute, ITagInfo { public int Value => 13; }

[AttributeUsage(AttributeTargets.All)]
public sealed class PairAttribute<TKey, TValue> : Attribute { public int Arity => 2; }

[Tag<int>(1), Tag<string>(2)] public class Many;
[IntTag(3)] public class Derived;
[Tag<long>(4)] public class Base;
public class Child : Base;
[Info<byte>] public interface IMarked;
[Info<int>] public class NonInheritedBase;
public class NonInheritedChild : NonInheritedBase;
[Pair<int, string>] public class Pair;
public class Plain;

static class Program
{
    static int Sum(Attribute[] attributes)
    {
        var sum = 0;
        foreach (var attribute in attributes) sum = sum * 31 + ((ITagInfo)attribute).Value;
        return sum;
    }

    static void Main()
    {
        Console.WriteLine(typeof(Many).IsDefined(typeof(TagAttribute<>), false) + " " + typeof(Plain).IsDefined(typeof(TagAttribute<>), true));
        Console.WriteLine(Sum((Attribute[])typeof(Many).GetCustomAttributes(typeof(TagAttribute<>), false)) + " " + typeof(Many).GetCustomAttributes(typeof(TagAttribute<>), false).Length);
        Console.WriteLine(((ITagInfo?)typeof(Derived).GetCustomAttribute(typeof(TagAttribute<>)))?.Value ?? -1);
        Console.WriteLine(Sum(Attribute.GetCustomAttributes(typeof(Child), typeof(TagAttribute<>), true)) + " " + Attribute.GetCustomAttributes(typeof(Child), typeof(TagAttribute<>), false).Length);
        Console.WriteLine(Attribute.IsDefined(typeof(NonInheritedChild), typeof(InfoAttribute<>), true) + " " + (((ITagInfo?)Attribute.GetCustomAttribute(typeof(IMarked), typeof(InfoAttribute<>)))?.Value ?? -1));
        Console.WriteLine(typeof(Pair).GetCustomAttribute(typeof(PairAttribute<,>)) is PairAttribute<int, string> pair ? pair.Arity : -1);
        Console.WriteLine(typeof(Many).GetCustomAttributes(typeof(TagAttribute<int>), false).Length);
        try { Console.WriteLine(typeof(Many).GetCustomAttribute(typeof(TagAttribute<>)) is null ? "none" : "one"); }
        catch (AmbiguousMatchException) { Console.WriteLine("ambiguous"); }
        var assembly = typeof(Program).Assembly;
        Console.WriteLine(Attribute.GetCustomAttributes(assembly, typeof(AssemblyMarkerAttribute)).Length + " " + (((ITagInfo?)Attribute.GetCustomAttribute(assembly, typeof(InfoAttribute<>)))?.Value ?? -1) + " " + Attribute.IsDefined(assembly, typeof(InfoAttribute<>)));
        foreach (var t in new[] { typeof(Many), typeof(IMarked), typeof(Plain) })
            Console.WriteLine(t.IsDefined(typeof(TagAttribute<>), true) + " " + Sum((Attribute[])t.GetCustomAttributes(typeof(TagAttribute<>), true)) + " " + (((ITagInfo?)t.GetCustomAttribute(typeof(InfoAttribute<>)))?.Value ?? -1));
    }
}
