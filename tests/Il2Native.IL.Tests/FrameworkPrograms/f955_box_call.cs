// The box-then-call fold (Ir/Importer.cs): a box made for one interface call of a value type calls the value's own
// method on a copy of the value in the frame. Only for a box used by that call alone: a box kept (an interface local)
// is one object, and what its method writes stays in it.
// IL2NATIVE_BOX_CALL_BREAK=1 (the rule broken: a box used again is called on a copy too) loses the counter's writes:
// the module no longer runs as .NET does.
using System;

interface ICounter { int Inc(); }
struct Counter : ICounter { int _n; public int Inc() => ++_n; }

static class P
{
    static void Main(string[] args)
    {
        var c = new Counter();
        ICounter i = c;
        int a = i.Inc(), b = i.Inc(), d = i.Inc() + args.Length;
        Console.WriteLine("kept " + a + " " + b + " " + d);
        // (boxed for one call each: each call is on its own copy, as .NET's own boxes are)
        Console.WriteLine("once " + ((ICounter)c).Inc() + " " + ((ICounter)c).Inc());
    }
}
