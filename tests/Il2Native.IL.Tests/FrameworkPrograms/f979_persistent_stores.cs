// Persistent stores (Memory/Groups.cs, PersistentValue): a store of a persistent readonly static's value cannot close a
// collectable cycle, since that object lives for the whole run. Last is a static anyone can write, not persistent: the
// store below makes a node point at itself, so Node stays cycle-capable and the cycle is collected once Last moves on.
// IL2NATIVE_PERSISTENT_BREAK=1 (the rule broken: every static's value taken as persistent) proves Node acyclic: the
// self-loop is never collected, and the exit check finds objects that no static reaches.
using System;
using System.Runtime.CompilerServices;

sealed class Node { public Node? Next; public string Name; public Node(string n) => Name = n; }

static class P
{
    static Node? Last;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Loop(string name)
    {
        var a = new Node(name);
        Last = a;
        a.Next = Last;
        Last = null;
        return a.Next!.Name;
    }

    static void Main()
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Loop(i == 0 ? "zero" : i == 1 ? "one" : "two"));
        GC.Collect();
        Console.WriteLine("done");
    }
}
