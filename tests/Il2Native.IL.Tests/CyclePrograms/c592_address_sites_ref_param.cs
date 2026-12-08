// live: 0
// Address sites (shift 2, Memory/AddressSites.cs): a store through a ref parameter (Put, not inlined) is placed at its calls:
// a ref to a local (a frame) and a ref to a class's field, making a cycle (the node refers back to what holds it); PutE, the
// same for a ref to an array element. Two methods must stay unplaced: PutViaDelegate's target is reached through a delegate
// (its callers are not known), and Keep stores its parameter's address into a ref field. Their stores close as before, and
// the program stays correct. IL2NATIVE_ADDRESS_SITES_BREAK=1: the field's store through Put closes nothing, and its cycles leak
// (the element's do not: its hub closes for the library's stores through object[] addresses anyway).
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
// (the unplaced cases' own types: their stores close as before, which would make Box's component close on its own and hide
// a heap store left unplaced under IL2NATIVE_ADDRESS_SITES_BREAK)
// (the element's own types and Put: an array's element hub also closes for the library's stores through object[] element
// addresses, which may alias Node[]'s; sharing Node, that would close Box's group too)
sealed class NodeE : Tracked { public object Back; public int Id; }
sealed class NodeD : Tracked { public object Back; public int Id; }
sealed class BoxD : Tracked { public NodeD Item; public int Id; }
sealed class NodeK : Tracked { public object Back; public int Id; }
sealed class BoxK : Tracked { public NodeK Item; public int Id; }

delegate void PutRef(ref NodeD slot, NodeD v);

ref struct RefHolder
{
    public ref NodeK R;
    public RefHolder(ref NodeK r) { R = ref r; }
}

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Put(ref Node slot, Node v) { slot = v; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void PutE(ref NodeE slot, NodeE v) { slot = v; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void PutViaDelegate(ref NodeD slot, NodeD v) { slot = v; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Keep(ref NodeK slot, NodeK v) { var k = new RefHolder(ref slot); k.R = v; }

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
        var a = new NodeE[2];
        PutE(ref a[1], new NodeE { Id = i + 2, Back = a });
        return ((NodeE[])a[1].Back).Length + a[1].Id;
    }

    static int Delegated(int i, PutRef d)
    {
        var b = new BoxD { Id = i };
        d(ref b.Item, new NodeD { Id = i + 3, Back = b });
        return b.Item.Id;
    }

    static int Kept(int i)
    {
        var b = new BoxK { Id = i };
        Keep(ref b.Item, new NodeK { Id = i + 4, Back = b });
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
