// live: 0
// Address sites (shift 2, Memory/AddressSites.cs): a ref parameter passed down a chain of calls (Outer -> Mid -> Put, none
// inlined) is placed at the chain's top callers: on a local (a frame) and on a class's field, where the stored node refers back
// to its holder (a cycle). The rule follows 3 callers' levels above the store (Outer, Mid, Put's callers); Deep5 is a fifth level of a
// chain of its own (Deep5 -> Deep4 -> OuterD -> MidD -> PutD), which it does not follow: those stores stay unplaced, and the
// program stays correct. IL2NATIVE_ADDRESS_SITES_BREAK=1: the field's cycles leak.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Node : Tracked { public Holder Owner; public int Id; }
sealed class Holder : Tracked { public Node Head; public int Id; }
// (the four-level chain on its own methods and types: a caller the rule does not follow leaves the whole chain unplaced,
// and its own stores close as before; on the same chain or types it would hide a heap store left unplaced under
// IL2NATIVE_ADDRESS_SITES_BREAK)
sealed class NodeD : Tracked { public HolderD Owner; public int Id; }
sealed class HolderD : Tracked { public NodeD Head; public int Id; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)] static void Put(ref Node slot, Node v) { slot = v; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Mid(ref Node slot, Node v) { Put(ref slot, v); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Outer(ref Node slot, Node v) { Mid(ref slot, v); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void PutD(ref NodeD slot, NodeD v) { slot = v; }
    [MethodImpl(MethodImplOptions.NoInlining)] static void MidD(ref NodeD slot, NodeD v) { PutD(ref slot, v); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void OuterD(ref NodeD slot, NodeD v) { MidD(ref slot, v); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Deep4(ref NodeD slot, NodeD v) { OuterD(ref slot, v); }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Deep5(ref NodeD slot, NodeD v) { Deep4(ref slot, v); }

    static int Local(int i)
    {
        Node n = null;
        Outer(ref n, new Node { Id = i });
        return n.Id;
    }

    static int Field(int i)
    {
        var h = new Holder { Id = i };
        Outer(ref h.Head, new Node { Id = i + 1, Owner = h });
        return h.Head.Owner.Id + h.Head.Id;
    }

    static int Deep(int i)
    {
        var h = new HolderD { Id = i };
        Deep5(ref h.Head, new NodeD { Id = i + 2, Owner = h });
        return h.Head.Id;
    }

    static void Main()
    {
        int total = 0;
        for (int i = 0; i < 6; i++) total += Local(i) + Field(i) + Deep(i);
        Console.WriteLine(total);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("live: " + Tracked.Live);
    }
}
