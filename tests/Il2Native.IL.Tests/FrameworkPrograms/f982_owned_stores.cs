// Owned stores (Memory/OwnedStores.cs, Owners.cs): a store after which no path leads from the value back to the container
// closes no cycle. Close's store does close one (Root's node holds the node it stores into), so Node stays cycle-capable
// and the pair is collected once the last reference goes.
// IL2NATIVE_OWNED_STORES_BREAK=1 (the rule broken: every store no earlier rule proves taken as Owned by Root) proves Node
// acyclic: the pair is never collected, and the exit check finds objects that no static reaches.
// Second case: Head's object (an Item, a type of its own) is also held by a detached item's Next, so the static is not
// Unique and the Root rule does not prove the store of that item into Head.Next. IL2NATIVE_OWNERS_BREAK=1 (the owners'
// solve broken: every key Unique) proves it, and that pair leaks the same way.
using System;
using System.Runtime.CompilerServices;

sealed class Node { public Node? Next; public string Name; public Node(string n) => Name = n; }
sealed class Item { public Item? Next; public string Name; public Item(string n) => Name = n; }

static class P
{
    static Node? Root;
    static Item? Head;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Unique(string name)
    {
        Head = new Item(name);
        var v = new Item("held " + name);
        v.Next = Head;
        Head.Next = v;
        var r = Head.Next.Next!.Name;
        Head = null;
        return r;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Close(Node from) => from.Next!.Next = Root;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Loop(string name)
    {
        var a = new Node(name);
        a.Next = new Node("next of " + name);
        Root = a;
        Close(a);
        Root = null;
        return a.Next.Next!.Name;
    }

    static void Main()
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Loop(i == 0 ? "zero" : i == 1 ? "one" : "two"));
        for (int i = 0; i < 3; i++) Console.WriteLine(Unique(i == 0 ? "zero" : i == 1 ? "one" : "two"));
        GC.Collect();
        Console.WriteLine("done");
    }
}
