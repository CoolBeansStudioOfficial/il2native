// Byrefs are invariant (ProgramBorrows.MayAlias, IL2NATIVE_NO_REF_INVARIANCE): a write through a ref of one reference
// type writes no field of another, unless Unsafe.As views something as that type, as Swap's caller does here: the
// write through a ref object replaces Holder.Box, so a node read from the old box before the call must stay counted
// across it. Break twin IL2NATIVE_REF_INVARIANCE_BREAK=1 (a slot aliases nothing of another type): the element
// is borrowed, the old box and its node are freed in Swap, and the reads after see the memory reused.
using System;
using System.Runtime.CompilerServices;
sealed class Node { public int V; public string Name; public Node(int v) { V = v; Name = "n" + v; } }
sealed class Box { public Node Item; public Box(Node n) { Item = n; } }
sealed class Holder { public Box Box = new(new Node(1)); }
static class P
{
    static object s_new = new Box(new Node(5));
    [MethodImpl(MethodImplOptions.NoInlining)] static void Swap(ref object slot) { slot = s_new; s_new = null!; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Run(Holder h)
    {
        var n = h.Box.Item;
        Swap(ref Unsafe.As<Box, object>(ref h.Box));
        var junk = new Box(new Node(999));
        return n.V + " " + n.Name + " " + junk.Item.V + " " + h.Box.Item.V;
    }
    static void Main()
    {
        Console.WriteLine(Run(new Holder()));
        // a ref of another type that is no view: Dictionary's entries through the array pool's ref Array writes
        var d = new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in "a B b C c c".Split(' ')) d[w] = d.TryGetValue(w, out var k) ? k + 1 : 1;
        Console.WriteLine(d["a"] + " " + d["b"] + " " + d["c"]);
    }
}
