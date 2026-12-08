// The IR inliner (Ir/Inline.cs): a virtual call is inlined as its target's body only when its one target is known: on a
// receiver made right there (a newobj, its type exact). A call whose receiver may be one of several classes keeps its
// dispatch.
// IL2NATIVE_INLINE_DEVIRT_BREAK=1 (the rule broken: any virtual call is inlined as its first target's body) gives every
// shape one class's answer: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;

// (each reads a field first: a callvirt whose callee dereferences this at once may be inlined on any receiver)
abstract class Shape { public int Extra; public abstract int Sides(); }
sealed class Tri : Shape { public override int Sides() => Extra + 3; }
sealed class Quad : Shape { public override int Sides() => Extra + 4; }
sealed class Hex : Shape { public override int Sides() => Extra + 6; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Shape Make(int i) => i == 0 ? new Tri() : i == 1 ? new Quad() : new Hex();

    // (no loop: guarded devirtualization would make a loop's call direct first)
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int SidesOf(Shape s) => s.Sides();

    static void Main(string[] args)
    {
        int made = new Quad().Sides() + new Hex().Sides();
        Console.WriteLine("made " + made);
        Console.WriteLine("0 " + SidesOf(Make(args.Length)));
        Console.WriteLine("1 " + SidesOf(Make(1 + args.Length)));
        Console.WriteLine("2 " + Make(2 + args.Length).Sides());
    }
}
