// A FirstChanceException handler is program code that runs at every throw (Rt.OnThrow, Rt.RaiseFirstChance: a call lowering adds,
// which no summary names). Here it replaces the object a static holds while a method has that object in a local it took from the
// static and uses in its catch: .NET's local keeps the first object alive, so the catch reads it. A compiler that borrowed the local
// from the static (no count of its own, valid while nothing may write the static) and counted only the method's own calls as writers
// would read a freed object there, which the next allocation of the same size reuses. Three shapes: an explicit throw, an index out of
// range (the helper's throw), and a throw caught inside a callee while the caller's local lives across the call.
using System;

sealed class Node
{
    public string Name;
    public int Mark;
    public Node(string name, int mark) { Name = name; Mark = mark; }
}

static class Program
{
    static Node s_node = new Node("first", 1);
    static bool s_armed;
    static int s_raised;

    static void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
    {
        if (!s_armed) return;
        s_armed = false;
        s_raised++;
        s_node = new Node("second", 2);
    }

    static string Run()
    {
        var n = s_node;
        try
        {
            s_armed = true;
            throw new InvalidOperationException("boom");
        }
        catch (InvalidOperationException)
        {
            var reuse = new Node("third", 3);
            return n.Name + " " + n.Mark + " / " + reuse.Name + " / " + s_node.Name;
        }
    }

    static string RunImplicit(int[] a, int i)
    {
        var n = s_node;
        try
        {
            s_armed = true;
            return a[i].ToString();
        }
        catch (IndexOutOfRangeException)
        {
            var reuse = new Node("fourth", 4);
            return n.Name + " " + n.Mark + " / " + reuse.Name + " / " + s_node.Name;
        }
    }

    // (the throw and its catch in a callee: the caller's local lives across the call, whose own effects must then hold the handler's)
    static int Inner()
    {
        try { s_armed = true; throw new FormatException(); }
        catch (FormatException) { return 1; }
    }

    static string RunAcross()
    {
        var n = s_node;
        int r = Inner();
        var reuse = new Node("fifth", 5);
        return n.Name + " " + n.Mark + " " + r + " / " + reuse.Name + " / " + s_node.Name;
    }

    static void Main()
    {
        AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
        Console.WriteLine("throw: " + Run());
        Console.WriteLine("index: " + RunImplicit(new int[2], 5));
        Console.WriteLine("across: " + RunAcross());
        Console.WriteLine("raised " + s_raised);
    }
}
