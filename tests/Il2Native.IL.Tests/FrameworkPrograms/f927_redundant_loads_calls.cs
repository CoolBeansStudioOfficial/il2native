// Redundant load elimination (Memory/RedundantLoads.cs): a second load of the same field of the same object is the first
// only when nothing between may write the field. A call that writes it (directly, through a recursive helper, through a
// virtual call, through a delegate) keeps the second load; a call that writes another field of the same object, or the
// same field of another object, lets them merge (the output is the same either way). IL2NATIVE_REDUNDANT_LOADS_BREAK=1 (the
// rule broken: a call writes nothing) reads the value from before the calls it cannot see into: "virtual 10 10",
// "delegate 20 20".
using System;

sealed class Counter { public int X; public int Y; }

abstract class Op { public abstract void Run(Counter c); }
sealed class AddTen : Op { public override void Run(Counter c) { c.X += 10; } }
sealed class TouchY : Op { public override void Run(Counter c) { c.Y += 1; } }

static class P
{
    // (recursive: never inlined, so its write is the call's)
    static void Bump(Counter c, int n) { if (n > 0) { c.X++; Bump(c, n - 1); } }
    static void BumpY(Counter c, int n) { if (n > 0) { c.Y++; BumpY(c, n - 1); } }

    static string Direct(Counter c) { int a = c.X; Bump(c, 3); int b = c.X; return a + " " + b; }
    static string Other(Counter c) { int a = c.X; BumpY(c, 3); int b = c.X; return a + " " + b; }
    static string Elsewhere(Counter c, Counter d) { int a = c.X; Bump(d, 2); int b = c.X; return a + " " + b; }
    static string Virtual(Counter c, Op op) { int a = c.X; op.Run(c); int b = c.X; return a + " " + b; }
    static string ViaDelegate(Counter c, Action<Counter> f) { int a = c.X; f(c); int b = c.X; return a + " " + b; }
    static int s_total;
    static void AddTotal(int n) { if (n > 0) { s_total += 2; AddTotal(n - 1); } }
    static string Static() { int a = s_total; AddTotal(2); int b = s_total; return a + " " + b; }

    static void Main(string[] args)
    {
        var c = new Counter { X = 7 };
        Console.WriteLine("direct " + Direct(c));
        Console.WriteLine("other field " + Other(c));
        Console.WriteLine("other object " + Elsewhere(c, new Counter()));
        Op[] ops = [new AddTen(), new TouchY()];
        Console.WriteLine("virtual " + Virtual(c, ops[args.Length]));
        Console.WriteLine("virtual other " + Virtual(c, ops[args.Length + 1]));
        Console.WriteLine("delegate " + ViaDelegate(c, x => x.X *= 2));
        s_total = 5;
        Console.WriteLine("static " + Static());
    }
}
