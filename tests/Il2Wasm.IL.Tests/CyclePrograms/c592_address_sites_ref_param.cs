// live: 0
// Address sites (shift 2, Memory/AddressSites.cs): a store through a ref parameter (Put, not inlined) is placed at its calls:
// a ref to a local (a frame), a ref to a class's field and a ref to an array element, both making cycles (the node refers back
// to what holds it). Two methods must stay unplaced: PutViaDelegate's target is reached through a delegate (its callers are
// not known), and Keep stores its parameter's address into a ref field. Their stores close as before, and the program stays
// correct. IL2WASM_ADDRESS_SITES_BREAK=1: the heap stores through Put close nothing, and the cycles leak.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Node : Tracked { public object Back; public int Id; }
sealed class Box : Tracked { public Node Item; public int Id; }

delegate void PutRef(ref Node slot, Node v);

ref struct RefHolder
{
    public ref Node R;
    public RefHolder(ref Node r) { R = ref r; }
}

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Put(ref Node slot, Node v) { slot = v; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void PutViaDelegate(ref Node slot, Node v) { slot = v; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Keep(ref Node slot, Node v) { var k = new RefHolder(ref slot); k.R = v; }

    static int Local(int i)
    {
        Node n = null;
        Put(ref n, new Node { Id = i });
        return n.Id;
    }

    static int Field(int i)
    {
        var b = new Box { Id = i };
        Put(ref b.Item, new Node { Id = i + 1, Back = b });
        return ((Box)b.Item.Back).Id + b.Item.Id;
    }

    static int Element(int i)
    {
        var a = new Node[2];
        Put(ref a[1], new Node { Id = i + 2, Back = a });
        return ((Node[])a[1].Back).Length + a[1].Id;
    }

    static int Delegated(int i, PutRef d)
    {
        var b = new Box { Id = i };
        d(ref b.Item, new Node { Id = i + 3, Back = b });
        return b.Item.Id;
    }

    static int Kept(int i)
    {
        var b = new Box { Id = i };
        Keep(ref b.Item, new Node { Id = i + 4, Back = b });
        return b.Item.Id;
    }

    static void Main()
    {
        var d = new PutRef(PutViaDelegate);   // (not a method group's conversion, which C# caches in a static: the leak check would count it)
        int total = 0;
        for (int i = 0; i < 6; i++) total += Local(i) + Field(i) + Element(i) + Delegated(i, d) + Kept(i);
        Console.WriteLine(total);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("live: " + Tracked.Live);
    }
}
