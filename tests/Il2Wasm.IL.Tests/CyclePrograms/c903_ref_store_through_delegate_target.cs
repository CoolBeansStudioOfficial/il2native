// live: 0
// A store through a ref parameter of a method called only through a delegate (a lambda's). The ref given to Invoke is a class field's,
// and the value stored refers back to the object holding the field: a cycle, which must be collected. Invoke has no body,
// so the address given to it escapes (TypeSets.Follows): the target's store goes to Slot(Node), and the field's readers
// must see it. On main no other store put a Node in Box.Item, no component was cycle-capable, and every Box leaked.
// (Only the delegate stores into Box.Item here: one direct store of a Node there would show the cycle by itself)
using System;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class Node : Tracked { public object Back; public int Id; }
sealed class Box : Tracked { public Node Item; public int Id; }

delegate void PutRef(ref Node slot, Node v);

static class P
{
    static int Calls;

    // (a lambda that captures: a delegate made at each call and freed with the rest. A static method's, as a method group,
    // C# caches in a static, and the leak check would count it)
    static int Delegated(int i)
    {
        var b = new Box { Id = i };
        int id = i;
        PutRef d = (ref Node slot, Node v) => { slot = v; Calls += id; };
        d(ref b.Item, new Node { Id = i + 1, Back = b });
        return b.Item.Id + ((Box)b.Item.Back).Id;
    }

    static void Main()
    {
        int total = 0;
        for (int i = 0; i < 6; i++) total += Delegated(i);
        Console.WriteLine(total + " " + Calls);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("live: " + Tracked.Live);
    }
}
