// live: 0
// B9a: the array model's writes and a ref store. An exact object[] is filled by Array.Copy from a Node[], by
// Array.SetValue (the boxed store) and through `ref arr[i]`, then read through the exact receiver; each read closes a cycle
// Holder -> Node -> Holder. Each write reaches the element key the exact read keeps.
using System;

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
    static void ByRef(ref object slot, object v) => slot = v;

    static int Round(int r)
    {
        var hs = new Holder[3];
        for (int i = 0; i < hs.Length; i++) hs[i] = new Holder { Tag = i };
        var home = new object[3];
        var src = new Node[] { new Node(r) { H = hs[0] } };
        Array.Copy(src, 0, home, 0, 1);
        Array a = home;
        a.SetValue(new Node(r + 1) { H = hs[1] }, 1);
        ByRef(ref home[2], new Node(r + 2) { H = hs[2] });
        int sum = 0;
        for (int i = 0; i < home.Length; i++) { hs[i].Slot = home[i]; sum += ((Node)hs[i].Slot!).Id; }
        return sum;
    }

    static void Main()
    {
        long total = 0;
        for (int r = 0; r < 40; r++) total += Round(r);
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(total);
    }
}
