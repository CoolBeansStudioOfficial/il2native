// An attribute query makes the attributes it returns with factories lowering emits (Lower/Assemblies.cs AttributeFactory, and
// Meta.AttributeSetter for a named argument): program code, the attribute's constructor and property setters, which no summary
// names. Here they replace the object a static holds while the caller has that object in a local it took from the static: .NET's
// local keeps the first object alive. A compiler that borrowed the local and counted only the query's own effects as writers would
// read a freed object, which the next allocation of the same size reuses, or read the static's old value again.
using System;

sealed class Node
{
    public string Name;
    public int Mark;
    public Node(string name, int mark) { Name = name; Mark = mark; }
}

[AttributeUsage(AttributeTargets.Class)]
sealed class TagAttribute : Attribute
{
    public TagAttribute(string name) { Program.s_node = new Node("ctor " + name, 2); }
    public string Extra { get => ""; set => Program.s_node = new Node("setter " + value, 3); }
}

[Tag("a")] class A { }
[Tag("b", Extra = "x")] class B { }

static class Program
{
    public static Node s_node = new Node("first", 1);

    static string Run(Type t)
    {
        var n = s_node;
        int count = t.GetCustomAttributes(typeof(TagAttribute), false).Length;
        var reuse = new Node("reuse", 9);
        return n.Name + " " + n.Mark + " " + count + " / " + reuse.Name + " / " + s_node.Name;
    }

    static void Main()
    {
        Console.WriteLine(Run(typeof(A)));
        Console.WriteLine(Run(typeof(B)));
        Console.WriteLine(Run(typeof(A)));
    }
}
