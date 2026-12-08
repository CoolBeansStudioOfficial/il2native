// Static keeps (Memory/Groups.cs, KeepsArg0): a static method that uses its first argument only to reach its fields
// lets that object out to nothing, so a fresh object passed to it is still fresh after the call. Attach is not such a
// method: it stores its first argument into the owner. The store after it then closes a two-node cycle, so Node stays
// cycle-capable and the cycle is collected.
// IL2NATIVE_STATIC_KEEPS_BREAK=1 (the rule broken: every static method taken as keeping its first argument in) proves
// Node acyclic: the cycle is never collected, and the exit check finds objects that no static reaches.
using System;
using System.Runtime.CompilerServices;

sealed class Node { public Node? Next; public string Name; public Node(string n) => Name = n; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Attach(Node n, Node owner) => owner.Next = n;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Loop(string name)
    {
        var a = new Node(name);
        var o = new Node("owner of " + name);
        Attach(a, o);
        a.Next = o;
        return a.Next.Next!.Name + " / " + o.Next.Next!.Name;
    }

    static void Main()
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Loop(i == 0 ? "zero" : i == 1 ? "one" : "two"));
        GC.Collect();
        Console.WriteLine("done");
    }
}
