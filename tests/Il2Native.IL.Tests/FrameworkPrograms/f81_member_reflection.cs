// Property, constructor and method reflection (SPEC 4.3): GetProperty, GetProperties (order, flags, indexers, static, read-only
// and write-only), PropertyInfo.GetValue and SetValue, GetConstructor and GetConstructors with ConstructorInfo.Invoke (by
// parameters, struct and class, an exception wrapped in TargetInvocationException), GetMethods in .NET's order, the attributes
// on members, and Activator.CreateInstance over types named at run time.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

[AttributeUsage(AttributeTargets.All, AllowMultiple = true)]
class TagAttribute : Attribute
{
    public string Text;
    public int Rank { get; set; }
    public TagAttribute(string text) { Text = text; }
}

struct Vec
{
    public int X, Y;
    public Vec(int x, int y) { X = x; Y = y; }
    public override string ToString() => $"({X},{Y})";
}

abstract class Shape
{
    public abstract double Area { get; }
    public string Name { get; protected set; } = "shape";
}

class Circle : Shape
{
    public double Radius { get; set; }
    public override double Area => 3 * Radius * Radius;
    public Circle() { Radius = 1; Name = "circle"; }
    public Circle(double r) { Radius = r; Name = "circle"; }
    private Circle(string s) { Radius = 0; Name = s; }
    static Circle() { }
}

class Box
{
    [Tag("number", Rank = 2)] public int Number { get; set; }
    [Tag("text")] public string Text { get; set; } = "t";
    public int ReadOnly { get; } = 5;
    public int WriteOnly { set { Number = value; } }
    public static int Counter { get; set; } = 100;
    private int Secret { get; set; } = 13;
    public int this[int i] { get => i * Number; set => Number = i + value; }
    public string this[string key, int n] => key + n;
    public Vec Where { get; set; }
    public Box() { }
    [Tag("ctor")] public Box(int n) { Number = n; }
    public Box(int n, string t) { Number = n; Text = t; }
    public Box(Vec v) { Where = v; }
    public Box(bool fail) { if (fail) throw new InvalidOperationException("ctor failed"); }
    [Tag("m1"), Tag("m2")] public int Twice(int x) => 2 * x;
    public static string Join(string a, string b = "dflt") => a + b;
    protected void Hidden() { }
    public override string ToString() => "Box" + Number;
}

static class Program
{
    static void Main()
    {
        var box = new Box { Number = 3 };
        foreach (var p in typeof(Box).GetProperties())
            Console.WriteLine("prop " + p.Name + " : " + p.PropertyType.Name + " r=" + p.CanRead + " w=" + p.CanWrite + " idx=" + p.GetIndexParameters().Length);
        foreach (var p in typeof(Box).GetProperties(BindingFlags.NonPublic | BindingFlags.Instance)) Console.WriteLine("nonpublic prop " + p.Name);
        foreach (var p in typeof(Box).GetProperties(BindingFlags.Public | BindingFlags.Static)) Console.WriteLine("static prop " + p.Name);
        var number = typeof(Box).GetProperty("Number")!;
        Console.WriteLine("Number: " + number.GetValue(box) + " " + number.GetMethod!.Name + " " + number.SetMethod!.Name);
        number.SetValue(box, 21);
        Console.WriteLine("Number now: " + box.Number);
        Console.WriteLine("ReadOnly: " + typeof(Box).GetProperty("ReadOnly")!.GetValue(box));
        try { typeof(Box).GetProperty("ReadOnly")!.SetValue(box, 1); Console.WriteLine("no exception"); } catch (ArgumentException e) { Console.WriteLine("ArgumentException"); }
        typeof(Box).GetProperty("WriteOnly")!.SetValue(box, 8);
        Console.WriteLine("WriteOnly: " + box.Number);
        Console.WriteLine("static: " + typeof(Box).GetProperty("Counter")!.GetValue(null));
        typeof(Box).GetProperty("Counter")!.SetValue(null, 101);
        Console.WriteLine("static now: " + Box.Counter);
        var secret = typeof(Box).GetProperty("Secret", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Console.WriteLine("Secret: " + secret.GetValue(box));
        var idx = typeof(Box).GetProperty("Item", new[] { typeof(int) })!;
        Console.WriteLine("indexer: " + idx.GetValue(box, new object[] { 2 }));
        idx.SetValue(box, 4, new object[] { 1 });
        Console.WriteLine("indexer set: " + box.Number);
        Console.WriteLine("indexer 2: " + typeof(Box).GetProperty("Item", new[] { typeof(string), typeof(int) })!.GetValue(box, new object[] { "k", 5 }));
        typeof(Box).GetProperty("Where")!.SetValue(box, new Vec(5, 6));
        Console.WriteLine("Where: " + typeof(Box).GetProperty("Where")!.GetValue(box));
        Console.WriteLine("inherited: " + typeof(Circle).GetProperty("Name")!.GetValue(new Circle(2)) + " " + typeof(Circle).GetProperty("Area")!.GetValue(new Circle(2)));
        Console.WriteLine("abstract: " + typeof(Shape).GetProperty("Area")!.GetValue(new Circle(3)));
        Console.WriteLine("declaring: " + typeof(Circle).GetProperty("Name")!.DeclaringType + " " + typeof(Circle).GetProperty("Name")!.ReflectedType);
        Console.WriteLine("setter protected: " + (typeof(Circle).GetProperty("Name")!.GetSetMethod() == null) + " " + (typeof(Circle).GetProperty("Name")!.GetSetMethod(true) != null));
        Console.WriteLine("missing: " + (typeof(Box).GetProperty("Nope") == null));

        // constructors
        foreach (var c in typeof(Box).GetConstructors())
            Console.WriteLine("ctor (" + string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ")");
        foreach (var c in typeof(Circle).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)) Console.WriteLine("private ctor " + c.GetParameters().Length);
        var c0 = typeof(Box).GetConstructor(Type.EmptyTypes)!;
        Console.WriteLine("ctor0: " + c0.Invoke(null) + " " + c0.IsPublic + " " + c0.IsStatic + " " + c0.Name);
        var c1 = typeof(Box).GetConstructor(new[] { typeof(int) })!;
        Console.WriteLine("ctor1: " + c1.Invoke(new object[] { 42 }));
        Console.WriteLine("ctor2: " + ((Box)typeof(Box).GetConstructor(new[] { typeof(int), typeof(string) })!.Invoke(new object[] { 1, "two" })).Text);
        Console.WriteLine("ctor struct arg: " + ((Box)typeof(Box).GetConstructor(new[] { typeof(Vec) })!.Invoke(new object[] { new Vec(7, 8) })).Where);
        var vc = typeof(Vec).GetConstructor(new[] { typeof(int), typeof(int) })!;
        Console.WriteLine("struct ctor: " + vc.Invoke(new object[] { 3, 4 }));
        try { typeof(Box).GetConstructor(new[] { typeof(bool) })!.Invoke(new object[] { true }); Console.WriteLine("no exception"); }
        catch (TargetInvocationException e) { Console.WriteLine("wrapped " + e.InnerException!.GetType().Name + " " + e.InnerException.Message); }
        Console.WriteLine("private: " + ((Circle)typeof(Circle).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(string) }, null)!.Invoke(new object[] { "hush" })).Name);
        Console.WriteLine("missing ctor: " + (typeof(Box).GetConstructor(new[] { typeof(double) }) == null));
        Console.WriteLine("abstract ctor: " + typeof(Shape).GetConstructors(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance).Length);
        try { typeof(Shape).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)[0].Invoke(null); Console.WriteLine("no exception"); }
        catch (MemberAccessException e) { Console.WriteLine("MemberAccessException"); }

        // Activator
        Console.WriteLine("activator: " + Activator.CreateInstance(typeof(Box)));
        Console.WriteLine("activator args: " + Activator.CreateInstance(typeof(Box), 9));
        Console.WriteLine("activator struct: " + Activator.CreateInstance(typeof(Vec)));
        Console.WriteLine("activator generic: " + Activator.CreateInstance<Circle>().Name);
        object o = Activator.CreateInstance(typeof(List<int>))!;
        Console.WriteLine("activator list: " + o.GetType().Name + " " + ((List<int>)o).Count);

        // methods
        foreach (var m in typeof(Box).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            Console.WriteLine("method " + m.Name + "(" + string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name + " " + p.Name)) + ") : " + m.ReturnType.Name + (m.IsStatic ? " static" : "") + (m.IsSpecialName ? " special" : ""));
        foreach (var m in typeof(Box).GetMethods(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)) Console.WriteLine("nonpublic " + m.Name);
        var join = typeof(Box).GetMethod("Join")!;
        Console.WriteLine("default: " + join.GetParameters()[1].HasDefaultValue + " " + join.GetParameters()[1].DefaultValue);
        Console.WriteLine("join: " + join.Invoke(null, new object[] { "a", "b" }));
        Console.WriteLine("join missing: " + join.Invoke(null, new object[] { "a", Type.Missing }));
        Console.WriteLine("overloads: " + typeof(Circle).GetConstructors().Length);

        // attributes
        foreach (var p in typeof(Box).GetProperties())
            foreach (var a in p.GetCustomAttributes(typeof(TagAttribute), false).Cast<TagAttribute>()) Console.WriteLine("attr on " + p.Name + ": " + a.Text + " " + a.Rank);
        var twice = typeof(Box).GetMethod("Twice")!;
        Console.WriteLine("method attrs: " + string.Join(",", twice.GetCustomAttributes<TagAttribute>().Select(a => a.Text).OrderBy(x => x)));
        Console.WriteLine("ctor attr: " + typeof(Box).GetConstructor(new[] { typeof(int) })!.GetCustomAttribute<TagAttribute>()!.Text);
        Console.WriteLine("defined: " + number.IsDefined(typeof(TagAttribute), false) + " " + typeof(Box).GetProperty("ReadOnly")!.IsDefined(typeof(TagAttribute), false));
        Console.WriteLine("Twice: " + twice.Invoke(box, new object[] { 21 }));
    }
}
