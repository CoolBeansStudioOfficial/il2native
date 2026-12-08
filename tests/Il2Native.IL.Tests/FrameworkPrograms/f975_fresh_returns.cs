// Fresh returns (Memory/Groups.cs, Trackable): a store into the object a fresh-returning method gave cannot close a
// cycle, since nothing else can reach that object yet. Pass returns its argument, which is not fresh: the store below
// makes a node point at itself, so Node stays cycle-capable and the cycle is collected once the last reference goes.
// IL2NATIVE_FRESH_RETURNS_BREAK=1 (the rule broken: every call that returns an object taken as fresh-returning) proves
// Node acyclic: the self-loop is never collected, and the exit check finds objects that no static reaches.
using System;
using System.Runtime.CompilerServices;

sealed class Node { public Node? Next; public string Name; public Node(string n) => Name = n; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Node Pass(Node n) => n;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Loop(string name)
    {
        var a = new Node(name);
        var b = Pass(a);
        b.Next = a;
        return a.Next!.Name;
    }

    static void Main()
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Loop(i == 0 ? "zero" : i == 1 ? "one" : "two"));
        GC.Collect();
        Console.WriteLine("done");
    }
}
