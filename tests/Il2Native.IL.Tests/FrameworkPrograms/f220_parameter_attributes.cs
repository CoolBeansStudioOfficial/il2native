// Parameter custom attributes (SPEC 3): ParameterInfo.IsDefined and GetCustomAttributes on a params array, a program attribute and a
// constructor parameter, from the parameter attribute lists of the reflection records.
using System;
using System.Linq;
using System.Reflection;

[AttributeUsage(AttributeTargets.Parameter)]
sealed class TagAttribute(string name) : Attribute { public string Name { get; } = name; }

static class Program
{
    public static int Sum(params int[] xs) => xs.Sum();
    public static void Tagged([Tag("first")] int a, int b, [Tag("third")] string c) { }

    static void Main()
    {
        var sum = typeof(Program).GetMethod("Sum")!;
        var p = sum.GetParameters()[0];
        Console.WriteLine($"params: {p.IsDefined(typeof(ParamArrayAttribute), false)} {p.GetCustomAttributes(typeof(ParamArrayAttribute), false).Length}");
        foreach (var q in typeof(Program).GetMethod("Tagged")!.GetParameters())
        {
            var t = q.GetCustomAttribute<TagAttribute>();
            Console.WriteLine($"{q.Name}: {(t == null ? "-" : t.Name)} {q.IsDefined(typeof(TagAttribute))}");
        }
        var ctor = typeof(Holder).GetConstructors()[0];
        Console.WriteLine($"ctor: {ctor.GetParameters()[0].GetCustomAttribute<TagAttribute>()?.Name}");
    }
}

sealed class Holder { public Holder([Tag("made")] int x) { } }
