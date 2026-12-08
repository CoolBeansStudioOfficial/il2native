// Type-set hubs (Memory/Groups.cs, TargetsNode): a slot whose solved set is known leads only to the types in that set,
// not to its declared type's whole cone. Payload is declared object and holds a Node here, so the hub leads back to
// Node: the store makes a node hold itself, Node stays cycle-capable and the cycle is collected.
// IL2NATIVE_TYPESET_HUBS_BREAK=1 (the rule broken: every solved slot taken as holding nothing) proves Node acyclic: the
// self-loop is never collected, and the exit check finds objects that no static reaches. The same for
// IL2NATIVE_TYPESETS_BREAK=1 (every key's solved set read as empty) and IL2NATIVE_DECLARED_FILTER_BREAK=1 (the declared
// type's filter inverted: a slot's set keeps only what the type does not admit), and IL2NATIVE_CHAIN_PROOFS_BREAK=1 (the
// down, fresh and iso proofs all broken).
using System;
using System.Runtime.CompilerServices;

sealed class Node { public object? Payload; public string Name; public Node(string n) => Name = n; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Loop(string name)
    {
        var a = new Node(name);
        a.Payload = a;
        return ((Node)a.Payload).Name;
    }

    static void Main()
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Loop(i == 0 ? "zero" : i == 1 ? "one" : "two"));
        GC.Collect();
        Console.WriteLine("done");
    }
}
