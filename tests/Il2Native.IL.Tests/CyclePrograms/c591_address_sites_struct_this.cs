// live: 0
// Address sites (shift 2, Memory/AddressSites.cs): a struct method's store through `this` (Slot.Set, not inlined) is placed at
// its calls. On a local Slot the store is a frame's and closes nothing; on holder.S it is a store into Holder.S's slot, whose
// hub it must still close or link: the node it stores refers back to the holder, a cycle that must be collected. A local Slot
// set and then copied into holder.S makes the same cycle through the struct copy, a store site of its own (the frame needs no
// hub for it). A Slot made over a field (`ref var r = ref h.S; r = new Slot(n)`): C# emits newobj then stobj, not a call of
// the constructor over the field's address, so it is a struct copy as well (a constructor's `this` on a heap address, R2,
// needs IL C# does not write). IL2NATIVE_ADDRESS_SITES_BREAK=1 (every origin a frame) leaves the heap stores unplaced and closing nothing: the
// cycles leak.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Node : Tracked { public Holder Owner; public int Id; }
sealed class Holder : Tracked { public Slot S; public int Id; }
// (the copies' own types: a copy's cycle would make Holder's component close on its own, and hide a heap store left
// unplaced under IL2NATIVE_ADDRESS_SITES_BREAK)
sealed class NodeC : Tracked { public HolderC Owner; public int Id; }
sealed class HolderC : Tracked { public SlotC S; public int Id; }

struct Slot
{
    public Node N;
    public int Count;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public Slot(Node n) { N = n; Count = 1; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Set(Node v) { N = v; Count++; }
}

struct SlotC
{
    public NodeC N;
    public int Count;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public SlotC(NodeC n) { N = n; Count = 1; }
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Set(NodeC v) { N = v; Count++; }
}

static class P
{
    // (on a local: a frame)
    static int Local(int i)
    {
        var s = new Slot();
        s.Set(new Node { Id = i });
        return s.N.Id + s.Count;
    }

    // (on a heap field: holder -> S.N -> node -> holder)
    static int Heap(int i)
    {
        var h = new Holder { Id = i };
        h.S.Set(new Node { Id = i + 1, Owner = h });
        return h.S.N.Owner.Id + h.S.Count;
    }

    // (set on a local, then the struct copied into the heap: the cycle is made by the copy)
    static int Copied(int i)
    {
        var h = new HolderC { Id = i };
        var s = new SlotC();
        s.Set(new NodeC { Id = i + 2, Owner = h });
        h.S = s;
        return h.S.N.Id + h.S.N.Owner.Id;
    }

    // (made over the field: newobj and stobj, a copy)
    static int InPlace(int i)
    {
        var h = new HolderC { Id = i };
        ref var r = ref h.S;
        r = new SlotC(new NodeC { Id = i + 3, Owner = h });
        return h.S.N.Owner.Id + h.S.Count;
    }

    static void Main()
    {
        int total = 0;
        for (int i = 0; i < 6; i++) total += Local(i) + Heap(i) + Copied(i) + InPlace(i);
        Console.WriteLine(total);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("live: " + Tracked.Live);
    }
}
