// live: 0
// A part and its owner (MEMORY-IR 5.2): the owner holds the part in a field, and the part refers back to its owner.
// The back reference is not counted while the part is in its owner's slot and nothing else holds it; a holder of the
// part keeps the owner alive, as .NET's does through the back reference; and when the part leaves the slot, or goes to
// another owner, nothing is freed early or left. The finalizers (of the owners; a part has none) say what was freed.
using System;

sealed class Part { public Owner? Up; public int V; }
sealed class Owner
{
    public static int Fin, Bad;
    public Part? P; public string Name;
    public Owner(string n) { Name = n; }
    ~Owner() { Fin++; if (Name.Length == 0 || (P != null && P.Up != this && P.Up != null && P.Up.Name.Length == 0)) Bad++; }
}

static class Program
{
    static Part? Keep;
    // the slot first, then the back reference (an encoder's fallback buffer: the buffer is made by a getter, then told its encoder)
    static void A(int i) { var o = new Owner("a" + i); var p = new Part { V = i }; o.P = p; p.Up = o; }
    // the back reference first (an object initializer), then the slot
    static void B(int i) { var o = new Owner("b" + i); o.P = new Part { V = i, Up = o }; }
    // a holder of the part outlives the code that made the owner: it keeps the owner
    static void C(int i) { var o = new Owner("c" + i); var p = new Part { V = i, Up = o }; o.P = p; Keep = p; }
    // the slot is overwritten while the old part is held outside: it stays valid, and keeps its owner
    static void D(int i)
    {
        var o = new Owner("d" + i); var p = new Part { V = i, Up = o }; o.P = p;
        var q = new Part { V = -i, Up = o }; var old = o.P; o.P = q; Keep = old;
    }
    // a holder that keeps the part and reads the owner through it, many times (the hold taken and let go over and over)
    static int G(int i)
    {
        var o = new Owner("i" + i); var p = new Part { V = i, Up = o }; o.P = p;
        int s = 0;
        for (int k = 0; k < 20; k++) { var h = o.P; s += h!.Up!.Name.Length + h.V; }
        return s;
    }

    static void Main()
    {
        int sum = 0;
        for (int i = 0; i < 100; i++) { A(i); B(i); sum += G(i); }
        C(1); Console.WriteLine(Keep!.Up!.Name + " " + Keep.V);
        D(2); Console.WriteLine(Keep!.Up!.Name + " " + Keep.V);
        Keep = null;
        GC.Collect(); GC.WaitForPendingFinalizers();
        Console.WriteLine(sum + " " + Owner.Fin + " " + Owner.Bad);
    }
}
