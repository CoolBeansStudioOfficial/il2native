// Shared generic code reaches a static of a type over its type argument through DynTypes.EnsureStatics (a call lowering adds, which no
// summary names), and that runs the type's static constructor the first time. Here the constructor replaces the object a static holds
// while the caller has that object in a local it took from the static: .NET's local keeps the first object alive. A compiler that
// borrowed the local and counted only the shared method's own effects as writers (no static constructor named there: the type is the
// argument's) would read a freed object, which the next allocation of the same size reuses, or read the static's old value again.
using System;

sealed class Node
{
    public string Name;
    public int Mark;
    public Node(string name, int mark) { Name = name; Mark = mark; }
}

class Holder<T>
{
    public static int X = Program.Replace(typeof(T).Name);
}

class A { } class B { }

static class Program
{
    public static Node s_node = new Node("first", 1);

    public static int Replace(string by) { s_node = new Node("by " + by, 2); return by.Length; }

    static int Get<T>() where T : class => Holder<T>.X;

    static string Run<T>() where T : class
    {
        var n = s_node;
        int x = Get<T>();
        var reuse = new Node("reuse", 3);
        return n.Name + " " + n.Mark + " " + x + " / " + reuse.Name + " / " + s_node.Name;
    }

    static void Main()
    {
        Console.WriteLine(Run<A>());
        Console.WriteLine(Run<B>());
        Console.WriteLine(Run<A>());
    }
}
