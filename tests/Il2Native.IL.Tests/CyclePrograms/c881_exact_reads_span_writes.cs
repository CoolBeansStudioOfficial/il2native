// live: 0
// B9a: an exact object[] filled only through Span<object> and MemoryMarshal's ref over its data, then read by ldelem with
// the exact array as the receiver; the read closes the cycle Holder -> Node -> Holder. The span's stores are element-slot
// stores of the array, which the exact read keeps.
using System;
using System.Runtime.InteropServices;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

// (the cycle closes only through the element read: Holder.Slot takes what the read gives, a Node, whose H is the holder;
// if the read missed the write path, Holder.Slot would hold no Node, the cycle would be in no group, and it would leak)
sealed class Holder : Tracked { public object? Slot; public int Tag; }

sealed class Node : Tracked { public readonly int Id; public Holder? H; public Node(int id) { Id = id; } }

static class Program
{
    static void Fill(Span<object> s, Holder h, int r)
    {
        s[1] = new Node(r + 1) { H = h };
        ref object first = ref MemoryMarshal.GetReference(s);
        first = new Node(r) { H = h };
    }

    static int Round(int r)
    {
        var h = new Holder { Tag = r };
        var arr = new object[2];
        Fill(arr, h, r);
        h.Slot = arr[0];
        var second = new Holder { Slot = arr[1] };
        return ((Node)h.Slot).Id + ((Node)second.Slot).Id;
    }

    static void Main()
    {
        long total = 0;
        for (int r = 0; r < 40; r++) total += Round(r);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(total);
    }
}
