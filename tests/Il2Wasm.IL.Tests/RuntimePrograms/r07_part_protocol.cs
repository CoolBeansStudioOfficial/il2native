// oracle: none
// The part protocol (docs/MEMORY-IR.md 5.2; Runtime.cs, "parts"), at the unit level: the runtime calls the owner-chain
// proofs' lowering will make, driven by hand. The objects are held by addresses whose counts the program keeps itself
// (each made with a count of 1 that the address holds; a plain count added and taken off by the runtime's own calls,
// PartRetain and PartRelease of an object that is no part), and the owner's part slot D and the part's back
// reference U are int fields, so nothing the compiler emits counts them: what counts them is the protocol, as the
// proofs' lowering will. The owner's destruction releases its part slot (its finalizer, standing in for the generated
// destroy: children first), and the part's releases U only when Rt.UpCountedAtDeath says U holds a count.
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
using System.Runtime.CompilerServices;
using Il2Wasm.Runtime;

class Owner
{
    public int D;
    ~Owner()
    {
        Console.WriteLine("owner dies");
        if (D != 0) { int d = D; D = 0; Rt.PartRelease(d, 0); }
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
        if (counted && U != 0) { int u = U; U = 0; Rt.PartRelease(u, 0); }
    }
}

static unsafe class Program
{
    static int UOff, DOff;

    // (an object whose one count the address holds)
    [MethodImpl(MethodImplOptions.NoInlining)] static int MakeOne<T>() where T : new() { var o = new T(); Rt.PartRetain(Rt.AddressOf(o), 0); return Rt.AddressOf(o); }
    static int Make<T>() where T : new() { int a = MakeOne<T>(); *(int*)a = 1; return a; }
    static int Count(int a) => *(int*)a;
    static void Inc(int a) => Rt.PartRetain(a, 0);
    static void Dec(int a) => Rt.PartRelease(a, 0);

    static void Attach(int o, int p)
    {
        Inc(p);                                         // the owning slot's count
        *(int*)(o + DOff) = p;
        Rt.PartAttach(o, p, UOff);
        Rt.UpStore(p, UOff, o);
    }

    static void Main()
    {
        int po = Make<Owner>(), pp = Make<Part>();
        DOff = (int)Unsafe.AsPointer(ref Rt.Borrow<Owner>(po).D) - po;
        UOff = (int)Unsafe.AsPointer(ref Rt.Borrow<Part>(pp).U) - pp;
        *(int*)po = 1000; *(int*)pp = 1000;             // (the probes are never freed)

        // 1: attached; the one outside holder of the part makes it hold its owner
        int o = Make<Owner>(), p = Make<Part>();
        Attach(o, p);
        Console.WriteLine($"1 attach: owner {Count(o)} part {Count(p)} {((*(int*)(p + 8) & Rt.PartAttachedBit) != 0 ? "attached" : "detached")}");
        Rt.PartRelease(p, UOff);
        Console.WriteLine($"1 holder gone: owner {Count(o)} part {Count(p)}");
        Rt.PartRetain(p, UOff);
        Console.WriteLine($"1 holder again: owner {Count(o)} part {Count(p)}");
        Rt.PartRelease(p, UOff);
        Console.WriteLine($"1 holder gone: owner {Count(o)} part {Count(p)}");
        Dec(o);                                         // the owner goes, its part with it (children first)

        // 2: detached while held from outside: the hold becomes U's count
        o = Make<Owner>(); p = Make<Part>();
        Attach(o, p);
        *(int*)(o + DOff) = 0;
        Rt.PartDetach(o, p, UOff);
        Console.WriteLine($"2 detached with a holder: owner {Count(o)} part {Count(p)} up-counted {Rt.UpCountedAtDeath(p)}");
        Dec(o);
        Console.WriteLine($"2 owner handle gone: owner {Count(o)}");
        Rt.UpStore(p, UOff, 0);                         // `p.U = null`: the counted U goes, the owner with it
        Console.WriteLine("2 U cleared");
        Dec(p);

        // 3: the owner's last handle goes while the part is held: the hold keeps it until the holder goes
        o = Make<Owner>(); p = Make<Part>();
        Attach(o, p);
        Dec(o);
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
        Dec(o);
        Console.WriteLine("done");
    }
}
