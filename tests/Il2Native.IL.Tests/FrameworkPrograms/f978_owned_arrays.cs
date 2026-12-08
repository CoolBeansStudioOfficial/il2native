// Owned arrays (Memory/Groups.cs, SealOwnedArrays): an array field whose arrays are the holder's own, and whose
// elements were all stored while fresh, leads to those arrays alone instead of to every array of the type. Here a bag's
// array gets a node that was already holding the bag, so the store closes a cycle: Bag.Items is not sealed, Bag and Node
// stay cycle-capable and the cycle is collected.
// IL2NATIVE_OWNED_ARRAYS_BREAK=1 (the rule broken: every candidate sealed, evidence against it ignored) proves the types
// acyclic: the cycle is never collected, and the exit check finds objects that no static reaches.
using System;
using System.Runtime.CompilerServices;

sealed class Node { public Bag? Owner; public string Name; public Node(string n) => Name = n; }
sealed class Bag { public Node[] Items = new Node[2]; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Loop(string name)
    {
        var b = new Bag();
        var n = new Node(name);
        n.Owner = b;
        b.Items[0] = n;
        return b.Items[0].Owner!.Items[0].Name;
    }

    static void Main()
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Loop(i == 0 ? "zero" : i == 1 ? "one" : "two"));
        GC.Collect();
        Console.WriteLine("done");
    }
}
