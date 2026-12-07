// DynamicallyAccessedMembers on a parameter, a field and a generic parameter (SPEC 6.6; docs/design/SHIFT-6.md 6.5): the Type
// values that reach each annotated place keep the members it names, and a field reflection writes is not a constant. As .NET.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

class P1 { public int A1 = 1; public string B1 = "b"; public void M1() { } }
class P2 { public int A2 = 2; public static int S2 = 22; }
class P3 { public int A3 { get; set; } = 3; public string B3 { get; } = "three"; public int Unused() => 0; }
class G1 { public G1() { } public string Hello() => "hello from G1"; public int Twice(int x) => 2 * x; private int _secret = 7; public int Secret => _secret; }
class W { public int Flag; public static int Count; }

static class Dam
{
    public static string Fields([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] Type t) =>
        string.Join(",", t.GetFields().Select(f => f.Name).OrderBy(n => n, StringComparer.Ordinal));

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
    public static Type Stored = typeof(object);

    public static string Props(object o) =>
        string.Join(",", Stored.GetProperties().Select(p => p.Name + "=" + p.GetValue(o)).OrderBy(n => n, StringComparer.Ordinal));

    public static string Methods<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] T>()
    {
        var names = typeof(T).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name).OrderBy(n => n, StringComparer.Ordinal);
        var made = Activator.CreateInstance(typeof(T));
        return string.Join(",", names) + " " + typeof(T).GetMethod("Hello")!.Invoke(made, null) + " " + typeof(T).GetMethod("Twice")!.Invoke(made, new object[] { 21 });
    }
}

static class Program
{
    static void Main()
    {
        Console.WriteLine("parameter: " + Dam.Fields(typeof(P1)) + " | " + Dam.Fields(typeof(P2)));
        Dam.Stored = typeof(P3);
        Console.WriteLine("field: " + Dam.Props(new P3()));
        Console.WriteLine("generic: " + Dam.Methods<G1>());
        // (a field only reflection writes: its value is what reflection wrote, not the constant the code alone would give)
        var w = new W();
        typeof(W).GetField("Flag")!.SetValue(w, 5);
        typeof(W).GetField("Count")!.SetValue(null, 9);
        Console.WriteLine("written: " + (w.Flag == 5 ? "five" : "not five") + " " + (W.Count == 9 ? "nine" : "not nine"));
        Console.WriteLine("value: " + typeof(P2).GetField("A2")!.GetValue(new P2()) + " " + typeof(P2).GetField("S2")!.GetValue(null));
    }
}
