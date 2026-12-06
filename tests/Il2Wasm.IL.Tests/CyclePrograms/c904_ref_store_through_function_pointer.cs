// live: 0
// The function-pointer sibling of c903: a class field's address given to a calli (delegate* with a ref parameter), whose
// target stores a value that refers back to the object holding the field. A calli has no AddrParam either; Follows does not
// follow an address into one (Opc.CallI is not among its uses), so the address escapes and the field's readers see the
// target's store through Slot(Node): the cycle is known and collected. Only the calli stores into Box.Item here.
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

static unsafe class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Put(ref Node slot, Node v) { slot = v; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ThroughPointer(int i, delegate*<ref Node, Node, void> put)
    {
        var b = new Box { Id = i };
        put(ref b.Item, new Node { Id = i + 1, Back = b });
        return b.Item.Id + ((Box)b.Item.Back).Id;
    }

    static void Main()
    {
        int total = 0;
        for (int i = 0; i < 6; i++) total += ThroughPointer(i, &Put);
        Console.WriteLine(total);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("live: " + Tracked.Live);
    }
}
