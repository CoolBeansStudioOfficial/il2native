// live: 1
// A FieldInfo from ldtoken of a field (an expression tree names it: FieldInfo.GetFieldFromHandle) and one from
// GetFields(): both are record entries, so their fields are in reflection's scope and SetValue through them is seen;
// the cycle it closes is collected, and another type's cycles are not closed by it.
using System;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

class Box : Tracked { public Box Peer; public string Note = ""; }
class Other : Tracked { public Other Back; }

static class P
{
    static void Main()
    {
        var b = new Box();
        Expression<Func<Box>> e = () => b.Peer;
        var peer = (FieldInfo)((MemberExpression)e.Body).Member;
        var note = typeof(Box).GetFields().Single(f => f.Name == "Note");
        for (int i = 0; i < 10; i++)
        {
            var x = new Box(); var y = new Box();
            peer.SetValue(x, y); peer.SetValue(y, x); note.SetValue(x, "n" + i);
            var o = new Other(); o.Back = new Other { Back = o };
            if (i == 9) Console.WriteLine(peer.Name + " " + ((Box)peer.GetValue(y)!).Note);
        }
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        Console.WriteLine(Tracked.Live);
        GC.KeepAlive(b);
    }
}
