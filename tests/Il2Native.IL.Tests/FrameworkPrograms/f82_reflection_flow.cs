// The trimming analysis's dataflow (SPEC 4.3): the Type a reflection call asks of is followed through parameters, returns,
// fields, locals and phis, GetType() on objects, generic arguments (typeof(T)) and DynamicallyAccessedMembers; where it
// cannot be followed (an array element, a virtual call) the members of the types the program constructs are kept. All
// of it as .NET answers.
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;

class A { public int X = 1; public int Y = 2; public string Z = "z"; public int Prop { get; set; } = 10; private int hidden = 4; }
class B { public int P { get; set; } = 5; public int Q = 6; public static string S = "static-b"; }
class C : A { public int W = 3; }
class Node { public Node Next; public Node[] Kids; public List<Node> More; public Type Of = typeof(Node); public int V = 1; public Node Self => this; }
sealed class D { public string Only = "only"; public D() { } public D(int n) { Only = "n" + n; } }
interface IPick { Type Which(); }
class PickA : IPick { public Type Which() => typeof(A); }
class PickB : IPick { public Type Which() => typeof(B); }

static class Util
{
    public static object? Read(Type t, string name, object o) => t.GetField(name)!.GetValue(o);
    public static string Names([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)] Type t) => string.Join(",", t.GetFields().Select(f => f.Name));
    public static string Describe<T>() => string.Join(",", typeof(T).GetProperties().Select(p => p.Name));
    public static string FieldsOf<T>(T value) => string.Join(",", value!.GetType().GetFields().Select(f => f.Name + "=" + f.GetValue(value)));
    public static Type Pick(bool b) => b ? typeof(A) : typeof(B);
    public static Type Stored = typeof(B);
    public static Type[] Many = { typeof(A), typeof(C) };
    public static string Show(Type t, BindingFlags flags) => string.Join(",", t.GetFields(flags).Select(f => f.Name));
    public static object? Make(Type t) => Activator.CreateInstance(t);
}

class Holder
{
    public Type Kind;
    public Holder(Type kind) { Kind = kind; }
    public string Fields() => string.Join(",", Kind.GetFields().Select(f => f.Name));
}

static class Program
{
    static void Main(string[] args)
    {
        var a = new A();
        Console.WriteLine("param: " + Util.Read(typeof(A), "Y", a) + " " + Util.Read(typeof(B), "Q", new B()));
        Console.WriteLine("dam: " + Util.Names(typeof(A)) + " | " + Util.Names(typeof(D)));
        Console.WriteLine("generic: " + Util.Describe<A>() + " | " + Util.Describe<B>());
        Console.WriteLine("gettype: " + Util.FieldsOf(a) + " | " + Util.FieldsOf(new C { W = 9 }));
        Console.WriteLine("local: " + Util.Show(typeof(C), BindingFlags.Public | BindingFlags.Instance));
        // a return that chooses
        Console.WriteLine("pick: " + Util.Show(Util.Pick(args.Length == 0), BindingFlags.Public | BindingFlags.Instance) + " | " + Util.Show(Util.Pick(args.Length > 0), BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static));
        // a field
        Console.WriteLine("field: " + Util.Show(Util.Stored, BindingFlags.Public | BindingFlags.Static));
        // a field of an object
        Console.WriteLine("holder: " + new Holder(typeof(A)).Fields() + " | " + new Holder(typeof(B)).Fields());
        // a type from an array: not followed (a warning); the members of the types the program constructs are kept
        foreach (var t in Util.Many) Console.WriteLine("array: " + t.Name + " " + Util.Show(t, BindingFlags.Public | BindingFlags.Instance));
        // virtual: not followed
        IPick[] picks = { new PickA(), new PickB() };
        foreach (var p in picks) Console.WriteLine("virtual: " + Util.Show(p.Which(), BindingFlags.Public | BindingFlags.Instance));
        // names
        Console.WriteLine("ignore case: " + typeof(A).GetField("x", BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance)?.Name);
        Console.WriteLine("case: " + (typeof(A).GetField("x") == null));
        // a Type argument chosen at run time among typeof constants
        Type chosen = args.Length > 5 ? typeof(D) : typeof(B);
        Console.WriteLine("chosen: " + chosen.GetFields().Length + " " + chosen.GetProperties().Length);
        // a Type passed as an object
        object boxed = typeof(A);
        Console.WriteLine("object: " + ((Type)boxed).GetFields().Length);
        // Activator over a parameter
        Console.WriteLine("activator: " + ((D)Util.Make(typeof(D))!).Only);
        Console.WriteLine("ctor via GetConstructor: " + ((D)typeof(D).GetConstructor(new[] { typeof(int) })!.Invoke(new object[] { 7 })).Only);
        // a type whose members refer back to it
        var node = new Node { V = 5 }; node.Next = node;
        Console.WriteLine("recursive: " + string.Join(",", typeof(Node).GetFields().Select(f => f.Name + ":" + f.FieldType.Name)) + " " + typeof(Node).GetProperty("Self")!.PropertyType.Name + " " + typeof(Node).GetField("Next")!.GetValue(node)!.GetType().GetField("V")!.GetValue(node));
        // GetMembers and GetMember
        Console.WriteLine("members: " + string.Join(",", typeof(B).GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly).Select(m => m.MemberType + ":" + m.Name)));
        Console.WriteLine("member: " + typeof(B).GetMember("Q")[0].MemberType);
        // TypeInfo
        Console.WriteLine("typeinfo: " + string.Join(",", typeof(A).GetTypeInfo().DeclaredFields.Select(f => f.Name)) + " " + typeof(B).GetTypeInfo().GetDeclaredProperty("P")?.Name);
        Console.WriteLine("runtime: " + string.Join(",", typeof(B).GetRuntimeFields().Select(f => f.Name)));
        // a generic class's members
        var list = new List<int> { 1, 2 };
        Console.WriteLine("generic type: " + list.GetType().GetProperty("Count")!.GetValue(list) + " " + list.GetType().GetMethod("Add")!.GetParameters()[0].ParameterType.Name);
    }
}
