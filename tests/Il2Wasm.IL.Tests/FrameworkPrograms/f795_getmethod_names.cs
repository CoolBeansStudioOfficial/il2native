// Type.GetMethod("name") with a constant name and with a name that flows in as an argument (SPEC 6.6; docs/design/SHIFT-6.md
// 6.5): the methods of that name are kept and callable, the others are not asked for. As .NET.
using System;
using System.Reflection;

class Greeter
{
    public string Hello() => "hello";
    public string Greet(string n) => "hi " + n;
    public static string Shout(string n) => n.ToUpperInvariant() + "!";
    public string Never() => "never";
}

static class Find
{
    // (each helper's name parameter has one constant from its callers: the engine's argument fact, read by the import's flow)
    public static MethodInfo By(Type t, string name) => t.GetMethod(name)!;
    public static object? Call(Type t, string name, object? target, params object[] args) => By(t, name).Invoke(target, args);
    public static MethodInfo Static(Type t, string name) => t.GetMethod(name, BindingFlags.Public | BindingFlags.Static)!;
}

static class Program
{
    static void Main(string[] args)
    {
        var g = new Greeter();
        Console.WriteLine("constant: " + typeof(Greeter).GetMethod("Hello")!.Invoke(g, null));
        Console.WriteLine("flowing: " + Find.Call(typeof(Greeter), "Greet", g, "you"));
        Console.WriteLine("flowing static: " + Find.Static(typeof(Greeter), "Shout").Invoke(null, new object[] { "hey" }));
        // (a name chosen at run time between two constants)
        string which = args.Length > 3 ? "Greet" : "Hello";
        var m = typeof(Greeter).GetMethod(which)!;
        Console.WriteLine("chosen: " + m.Name + " " + m.Invoke(g, m.GetParameters().Length == 0 ? null : new object[] { "x" }));
        Console.WriteLine("missing: " + (typeof(Greeter).GetMethod("Absent") == null));
    }
}
