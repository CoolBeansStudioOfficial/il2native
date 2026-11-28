// oracle: none
// The part protocol (docs/MEMORY-IR.md 5.2; Runtime.cs, "parts"), at the unit level: the runtime calls the owner-chain
// proofs' lowering will make, driven by hand. The objects are held by addresses whose counts the program keeps itself
// (Rt.Retain/Release of Rt.Borrow), and the owner's part slot D and the part's back reference U are int fields, so
// nothing the compiler emits counts them: what counts them is the protocol, as the proofs' lowering will. The owner's
// destruction releases its part slot (its finalizer, standing in for the generated destroy: children first), and the
// part's releases U only when Rt.UpCountedAtDeath says U holds a count.
// out: 1 attach: owner 2 part 2 attached
// out: 1 holder gone: owner 1 part 1
// out: 1 holder again: owner 2 part 2
// out: 1 holder gone: owner 1 part 1
// out: owner dies
// out: part dies (U counted False)
// out: 2 detached with a holder: owner 2 part 1 up-counted True
// out: 2 owner handle gone: owner 1
// out: owner dies
// out: 2 U cleared
// out: part dies (U counted True)
// out: 3 owner kept by the hold: owner 1 part 2
// out: owner dies
// out: part dies (U counted False)
// out: 4 detached, no holder: part freed
// out: part dies (U counted False)
// out: 4 owner 1
// out: owner dies
// out: done
using System;
using Il2Wasm.Runtime;

class Owner
{
    public int D;
    ~Owner()
    {
        Console.WriteLine("owner dies");
        if (D != 0) { int d = D; D = 0; Rt.Release(Rt.Borrow<object>(d)); }
    }
}

class Part
{
    public int U;
    ~Part()
    {
        int self = Rt.AddressOf(this);
        bool counted = Rt.UpCountedAtDeath(self);
        Console.WriteLine("part dies (U counted " + counted + ")");
        if (counted && U != 0) { int u = U; U = 0; Rt.Release(Rt.Borrow<object>(u)); }
    }
}

static unsafe class Program
{
    static int Make<T>() where T : new() { var o = new T(); Rt.Retain(o); return Rt.AddressOf(o); }
    static int Count(int a) => Mem.LoadI32(a);
    static int UOff, DOff;

    static void Attach(int o, int p)
    {
        Rt.Retain(Rt.Borrow<object>(p));            // the owning slot's count
        *(int*)(o + DOff) = p;
        Rt.PartAttach(o, p, UOff);
        Rt.UpStore(p, UOff, o);
    }

    static void Main()
    {
        var po = new Owner(); var pp = new Part();
        fixed (int* d = &po.D) DOff = (int)d - Rt.AddressOf(po);
        fixed (int* u = &pp.U) UOff = (int)u - Rt.AddressOf(pp);
        GC.SuppressFinalize(po); GC.SuppressFinalize(pp);
        po = null; pp = null;

        // 1: attached; the one outside holder of the part makes it hold its owner
        int o = Make<Owner>(), p = Make<Part>();
        Attach(o, p);
        Console.WriteLine($"1 attach: owner {Count(o)} part {Count(p)} {((Mem.LoadI32(p + 8) & Rt.PartAttachedBit) != 0 ? "attached" : "detached")}");
        Rt.PartRelease(p, UOff);
        Console.WriteLine($"1 holder gone: owner {Count(o)} part {Count(p)}");
        Rt.PartRetain(p, UOff);
        Console.WriteLine($"1 holder again: owner {Count(o)} part {Count(p)}");
        Rt.PartRelease(p, UOff);
        Console.WriteLine($"1 holder gone: owner {Count(o)} part {Count(p)}");
        Rt.Release(Rt.Borrow<object>(o));             // the owner goes, its part with it (children first)

        // 2: detached while held from outside: the hold becomes U's count
        o = Make<Owner>(); p = Make<Part>();
        Attach(o, p);
        *(int*)(o + DOff) = 0;
        Rt.PartDetach(o, p, UOff);
        Console.WriteLine($"2 detached with a holder: owner {Count(o)} part {Count(p)} up-counted {Rt.UpCountedAtDeath(p)}");
        Rt.Release(Rt.Borrow<object>(o));
        Console.WriteLine($"2 owner handle gone: owner {Count(o)}");
        Rt.UpStore(p, UOff, 0);                         // `p.U = null`: the counted U goes, the owner with it
        Console.WriteLine("2 U cleared");
        Rt.Release(Rt.Borrow<object>(p));

        // 3: the owner's last handle goes while the part is held: the hold keeps it until the holder goes
        o = Make<Owner>(); p = Make<Part>();
        Attach(o, p);
        Rt.Release(Rt.Borrow<object>(o));
        Console.WriteLine($"3 owner kept by the hold: owner {Count(o)} part {Count(p)}");
        Rt.PartRelease(p, UOff);                        // the owner goes, and its part

        // 4: detached with no outside holder: the part goes at once, its U uncounted
        o = Make<Owner>(); p = Make<Part>();
        Attach(o, p);
        Rt.PartRelease(p, UOff);
        *(int*)(o + DOff) = 0;
        Console.WriteLine("4 detached, no holder: part freed");
        Rt.PartDetach(o, p, UOff);
        Console.WriteLine($"4 owner {Count(o)}");
        Rt.Release(Rt.Borrow<object>(o));
        Console.WriteLine("done");
    }
}
