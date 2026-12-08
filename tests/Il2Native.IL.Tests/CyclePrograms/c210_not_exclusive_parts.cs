// live: 0
// Owners and parts where the part is stored into a slot that is not new (given to a second owner, held by two): no part pair
// (the slot is stored only fresh parts for one), so the group fallback frees them (c204 has the pairs).
using System;

sealed class Part { public Owner? Up; public int V; }
sealed class Owner
{
    public static int Fin;
    public Part? P; public string Name;
    public Owner(string n) { Name = n; }
    ~Owner() { Fin++; }
}

static class Program
{
    // the part is given to another owner: the first owner is freed with its slot, the second holds it
    static void E(int i)
    {
        var o1 = new Owner("e" + i); var o2 = new Owner("f" + i);
        var p = new Part { V = i, Up = o1 }; o1.P = p; p.Up = o2; o2.P = p;
        o1.P = null;
    }
    // the same part in the slots of two owners, and its back reference to the first: the second's slot is a plain reference
    static void F(int i)
    {
        var o1 = new Owner("g" + i); var o2 = new Owner("h" + i);
        var p = new Part { V = i, Up = o1 }; o1.P = p; o2.P = p;
    }

    static void Main()
    {
        for (int i = 0; i < 100; i++) { E(i); F(i); }
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine(Owner.Fin);
    }
}
