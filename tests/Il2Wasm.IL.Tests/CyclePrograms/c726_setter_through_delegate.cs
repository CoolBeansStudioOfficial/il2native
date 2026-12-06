// live: 0
// Parameter-store summaries and callers the solve cannot see (docs/design/SHIFT-5.md 3.3): a setter called directly on one holder type
// and, for another, only through delegates (its address taken: the solve sees no call, so its own store writes the wild key) and an
// interface. A cycle closed only through the delegate's store must still be found and freed, and what each read sees is .NET's.
using System;
using System.Collections.Generic;

class Tracked
{
    public static int Live;
    public Tracked() { System.Threading.Interlocked.Increment(ref Live); }
    ~Tracked() { System.Threading.Interlocked.Decrement(ref Live); }
}

interface IHolder { void Hold(Tracked t); }

abstract class Box : Tracked, IHolder
{
    public Tracked Held;
    public void Put(Tracked t) { Held = t; }
    public void Hold(Tracked t) { Held = t; }
}

sealed class Plain : Box { }
sealed class Ring : Box { public Ring Next; }
sealed class Payload : Tracked { public Box Back; }

static class P
{
    static void Collect() { for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); } }

    static string Round(int n)
    {
        var plain = new Plain();
        plain.Put(new Payload());
        var rings = new List<Ring>();
        var setters = new List<Action<Tracked>>();
        for (int i = 0; i < 5; i++) { var r = new Ring(); rings.Add(r); setters.Add(r.Put); }
        for (int i = 0; i < rings.Count; i++)
        {
            var p = new Payload { Back = rings[i] };
            if (i % 2 == 0) setters[i](p); else ((IHolder)rings[i]).Hold(p);   // (Ring -> Payload -> Ring: closed only here)
            rings[i].Next = rings[(i + 1) % rings.Count];
        }
        setters.Clear();
        int back = 0;
        foreach (var r in rings) if (r.Held is Payload p && p.Back == r) back++;
        return $"{n}: plain {(plain.Held is Payload ? "payload" : "?")}, rings {back}";
    }

    static void Main()
    {
        for (int n = 0; n < 3; n++)
        {
            Console.WriteLine(Round(n));
            Collect();
            Console.WriteLine("live " + Tracked.Live);
        }
    }
}
