// live: 1
// SetValue itself closes a cycle: Link.Next is set by reflection, from a to b and from b to a. Link's field is settable, so its
// hub is closed and the pair is collected as a group once nothing else holds it (Memory/ReflectWrites.cs).
using System;
using System.Reflection;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Link : Tracked { public Link Next; public int Id; }
class Keep { public Link Held; }

static class P
{
    static readonly FieldInfo s_next = typeof(Link).GetField("Next")!;

    static void Pair(Keep k, int i)
    {
        var a = new Link { Id = i }; var b = new Link { Id = i + 1 };
        s_next.SetValue(a, b);
        s_next.SetValue(b, a);
        k.Held = a;
        Console.WriteLine(((Link)s_next.GetValue(k.Held)!).Id + " " + k.Held.Next.Next.Id);
    }

    static void Main()
    {
        var k = new Keep();
        for (int i = 0; i < 20; i += 2) Pair(k, i);
        k.Held = null;
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        GC.KeepAlive(k);
    }
}
