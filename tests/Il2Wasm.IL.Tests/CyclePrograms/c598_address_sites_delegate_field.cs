// live: 0
// Address sites and an init-only delegate field (Groups.DelegateFieldTargets): Holder.D is set in one constructor directly and
// in the other through a placed ref helper (Set, not inlined, its callers known). The direct store's target (First) refers to
// nothing; the helper's (Second) refers back to its holder: a cycle through the delegate. The targets of the field's delegates are known only when every store into the field
// is seen; a store through an address placed at its calls (address sites' TypeSets hook) is one of them, so the field must
// stay unresolved (the targets "any") and Second's cycle must close. With the field's targets First's alone, D's hub would
// stay open and every Second's cycle would leak.
using System;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

sealed class First : Tracked
{
    public int Calls;
    public void Run() { Calls++; }
}

sealed class Second : Tracked
{
    public Holder H;
    public void Run() { H.Count += 10; }
}

sealed class Holder : Tracked
{
    public readonly Action D;
    public int Count;

    public Holder(int i)
    {
        var f = new First();
        D = new Action(f.Run);
        Count = 1;
    }

    public Holder(string s)
    {
        var t = new Second { H = this };
        P.Set(ref D, new Action(t.Run));
    }
}

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Set(ref Action slot, Action v) { slot = v; }

    static void Main()
    {
        int total = 0;
        for (int i = 0; i < 6; i++)
        {
            var a = new Holder(i);
            var b = new Holder("s");
            a.D();
            b.D();
            total += a.Count + b.Count;
        }
        Console.WriteLine(total);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("live: " + Tracked.Live);
    }
}
