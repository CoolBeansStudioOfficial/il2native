// live: 0
// Setter sites and site hubs per holder (shift 2, Groups.cs): a base class's field stored by one setter on the base (Base.SetNext,
// not inlined) for two subclasses. Shift 5's holder keys write the setter's store at each call by the receiver's exact type; the
// groups prove the setter's store at each call too, with the hubs of the holders that call's receiver can be. The A objects make
// rings through the field, their only cycles (unproven stores: A's holder hub closes, and only it makes A an arena type). Each new B points at the chain made so far, a store into a
// fresh object that the call proves; in the setter's body, whose receiver may be an A, it is unproven and would close B's hub
// too, and B would join the arena for nothing. The ring's receiver is a Base-typed variable that only holds A objects: the site
// takes A's hub alone from the type solve's set. The rings must still be collected: IL2NATIVE_SITE_HOLDERS_BREAK=1 (each site gets
// the hubs of the holders its receiver cannot be) and IL2NATIVE_SETTER_SITES_BREAK=1 (every setter call taken as proven) leave
// A's hub open, and the rings leak.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Tracked
{
    public static int Live;
    public Tracked() { Live++; }
    ~Tracked() { Live--; }
}

abstract class Base : Tracked
{
    public Base Next;
    public int Id;
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void SetNext(Base n) { Next = n; }
}

sealed class A : Base { public double Weight = 1.5; }
sealed class B : Base { public string Tag = ""; }

static class P
{
    static int Ring(int n)
    {
        var first = new A { Id = 0 };
        Base last = first;
        for (int i = 1; i < n; i++)
        {
            var a = new A { Id = i };
            last.SetNext(a);
            last = a;
        }
        last.SetNext(first);
        int sum = 0;
        Base c = first;
        for (int i = 0; i < 2 * n; i++) { sum += c.Id; c = c.Next; }
        return sum;
    }

    static int Chain(int n)
    {
        B cur = new B { Id = 1, Tag = "h" };
        for (int i = 0; i < n; i++)
        {
            var b = new B { Id = i + 2, Tag = "b" + i };
            b.SetNext(cur);
            cur = b;
        }
        int sum = 0;
        for (Base x = cur; x != null; x = x.Next) sum += x.Id;
        return sum;
    }

    static void Main()
    {
        int total = 0;
        for (int r = 0; r < 5; r++) total += Ring(4 + r) + Chain(3 + r);
        Console.WriteLine(total);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("live: " + Tracked.Live);
    }
}
