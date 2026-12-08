// Fresh parameters (Memory/Groups.cs, EntrySet and ArgFresh): a parameter every caller passes a new object for is fresh at
// the callee's entry, so a store into it cannot close a cycle. Here Link's first argument is the object its second one
// names, not a new one: the store makes a node point at itself, so Node stays cycle-capable and the cycle is collected.
// IL2NATIVE_FRESH_PARAMS_BREAK=1 (the rule broken: every object parameter taken as given fresh) proves Node acyclic: the
// self-loop is never collected, and the exit check finds objects that no static reaches.
using System;
using System.Runtime.CompilerServices;

sealed class Node { public Node? Next; public string Name; public Node(string n) => Name = n; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Node Pass(Node n) => n;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Link(Node into, Node to) => into.Next = to;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Loop(string name)
    {
        var a = new Node(name);
        Link(Pass(a), a);
        return a.Next!.Name;
    }

    static void Main()
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Loop(i == 0 ? "zero" : i == 1 ? "one" : "two"));
        GC.Collect();
        Console.WriteLine("done");
    }
}
