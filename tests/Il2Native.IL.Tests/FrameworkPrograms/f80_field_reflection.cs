// Field reflection (SPEC 6.6): typeof(X).GetField(name, flags) and GetFields(flags) find the fields the program names, in
// metadata order, derived type first; FieldInfo.GetValue and SetValue read and write them (boxing and unboxing as .NET does:
// a value-type field boxed, a null into a value-type field its default, a wrong type an ArgumentException); the literals of an
// enum (GetField(name).GetValue(null), GetFields(Public | Static)) and a const; the exceptions .NET throws.
using System;
using System.Reflection;

enum Color { Red, Green = 5, Blue }

[Flags] enum Mask : byte { None = 0, A = 1, B = 2 }

struct Pt { public int X; public int Y; }

class Base
{
    public int BaseCount = 1;
    private string secret = "base-secret";
    public static string Shared = "shared";
}

class Thing : Base
{
    public int Count = 7;
    public string Name = "thing";
    public double Ratio = 0.5;
    public Pt Where = new Pt { X = 3, Y = 4 };
    public Color Tint = Color.Green;
    public int? Maybe = 9;
    public readonly int Fixed = 11;
    private long hidden = 99;
    public const int Limit = 100;
    public const string Label = "lbl";
    public static int Calls = 5;
    public object Any = "any";
    public int[] Numbers = { 1, 2, 3 };
    public static readonly string Tag = "tag";
    public long Hidden => hidden;
}

static class Program
{
    static void Main()
    {
        var t = new Thing();
        var f = typeof(Thing).GetField("Count");
        Console.WriteLine("Count: " + f!.Name + " " + f.FieldType + " " + f.GetValue(t) + " " + f.IsStatic + " " + f.IsPublic);
        f.SetValue(t, 42);
        Console.WriteLine("after set: " + t.Count + " " + f.GetValue(t));
        typeof(Thing).GetField("Name")!.SetValue(t, "renamed");
        Console.WriteLine("Name: " + t.Name);
        Console.WriteLine("Ratio: " + typeof(Thing).GetField("Ratio")!.GetValue(t));
        var where = typeof(Thing).GetField("Where")!;
        var pt = (Pt)where.GetValue(t)!;
        Console.WriteLine("Where: " + pt.X + "," + pt.Y);
        where.SetValue(t, new Pt { X = 8, Y = 9 });
        Console.WriteLine("Where now: " + t.Where.X + "," + t.Where.Y);
        Console.WriteLine("Tint: " + typeof(Thing).GetField("Tint")!.GetValue(t));
        typeof(Thing).GetField("Tint")!.SetValue(t, Color.Blue);
        Console.WriteLine("Tint now: " + t.Tint);
        Console.WriteLine("Maybe: " + typeof(Thing).GetField("Maybe")!.GetValue(t));
        typeof(Thing).GetField("Maybe")!.SetValue(t, null);
        Console.WriteLine("Maybe null: " + (t.Maybe == null));
        Console.WriteLine("Fixed: " + typeof(Thing).GetField("Fixed")!.GetValue(t) + " " + typeof(Thing).GetField("Fixed")!.IsInitOnly);
        Console.WriteLine("Limit: " + typeof(Thing).GetField("Limit")!.GetValue(null) + " " + typeof(Thing).GetField("Limit")!.IsLiteral);
        Console.WriteLine("Label: " + typeof(Thing).GetField("Label")!.GetValue(null));
        Console.WriteLine("Calls: " + typeof(Thing).GetField("Calls")!.GetValue(null));
        typeof(Thing).GetField("Calls")!.SetValue(null, 6);
        Console.WriteLine("Calls now: " + Thing.Calls);
        Console.WriteLine("Tag: " + typeof(Thing).GetField("Tag")!.GetValue(null));
        // a null into a value-type field is its default
        f.SetValue(t, null);
        Console.WriteLine("null into int: " + t.Count);
        // private and inherited
        Console.WriteLine("hidden public: " + (typeof(Thing).GetField("hidden") == null));
        var hidden = typeof(Thing).GetField("hidden", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Console.WriteLine("hidden: " + hidden.GetValue(t) + " " + hidden.IsPrivate);
        hidden.SetValue(t, 5L);
        Console.WriteLine("hidden now: " + t.Hidden);
        Console.WriteLine("inherited: " + typeof(Thing).GetField("BaseCount")!.GetValue(t) + " " + typeof(Thing).GetField("BaseCount")!.DeclaringType + " " + typeof(Thing).GetField("BaseCount")!.ReflectedType);
        Console.WriteLine("base private not seen: " + (typeof(Thing).GetField("secret", BindingFlags.NonPublic | BindingFlags.Instance) == null));
        Console.WriteLine("base secret: " + typeof(Base).GetField("secret", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(t));
        Console.WriteLine("missing: " + (typeof(Thing).GetField("Nope") == null));
        // the list, in order
        foreach (var x in typeof(Thing).GetFields()) Console.WriteLine("public: " + x.Name + " : " + x.FieldType.Name + (x.IsStatic ? " static" : "") + (x.IsLiteral ? " literal" : ""));
        foreach (var x in typeof(Thing).GetFields(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)) Console.WriteLine("nonpublic: " + x.Name);
        foreach (var x in typeof(Thing).GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)) Console.WriteLine("static: " + x.Name);
        // enums
        foreach (var x in typeof(Color).GetFields(BindingFlags.Public | BindingFlags.Static)) Console.WriteLine("Color." + x.Name + " = " + x.GetValue(null) + " raw " + x.GetRawConstantValue());
        Console.WriteLine("enum fields: " + typeof(Color).GetFields().Length);
        var vf = typeof(Color).GetField("value__")!;
        Console.WriteLine("value__: " + vf.FieldType + " " + vf.IsSpecialName);
        Console.WriteLine("Color.Green: " + typeof(Color).GetField("Green")!.GetValue(null) + " " + (typeof(Color).GetField("Green")!.GetValue(null) is Color));
        Console.WriteLine("Mask: " + typeof(Mask).GetField("B")!.GetValue(null) + " " + typeof(Mask).GetField("B")!.GetRawConstantValue());
        // errors
        try { f.GetValue(null); Console.WriteLine("no exception"); } catch (TargetException e) { Console.WriteLine("TargetException " + e.GetType().Name); }
        try { f.GetValue("not a thing"); Console.WriteLine("no exception"); } catch (ArgumentException e) { Console.WriteLine("ArgumentException " + e.GetType().Name); }
        try { f.SetValue(t, "text"); Console.WriteLine("no exception"); } catch (ArgumentException e) { Console.WriteLine("ArgumentException " + e.GetType().Name); }
        try { typeof(Thing).GetField("Limit")!.SetValue(null, 1); Console.WriteLine("no exception"); } catch (FieldAccessException e) { Console.WriteLine("FieldAccessException"); }
        // widening: an int into a long field
        hidden.SetValue(t, 7);
        Console.WriteLine("widened: " + t.Hidden);
        // reference types
        typeof(Thing).GetField("Any")!.SetValue(t, 12);
        Console.WriteLine("Any: " + t.Any);
        var nums = (int[])typeof(Thing).GetField("Numbers")!.GetValue(t)!;
        Console.WriteLine("Numbers: " + nums.Length + " " + nums[2]);
        Console.WriteLine("same object: " + ReferenceEquals(nums, t.Numbers));
        // the field of an object's GetType()
        object o = new Thing { Count = 3 };
        Console.WriteLine("GetType: " + o.GetType().GetField("Count")!.GetValue(o));
    }
}
