// Shift 2's uniqueness: a store through a reinterpreted address (Unsafe.As of a field's ref) is a store into that field, so a
// value held elsewhere stored there makes the field Shared; the field then reads the other object.
// owners: shared Pair.Left
using System;
using System.Runtime.CompilerServices;

class Thing { public int N; public Thing(int n) { N = n; } }
sealed class Pair { public Thing? Left; public Thing? Right; }

static class Program
{
    static void Main()
    {
        var p = new Pair { Left = new Thing(1), Right = new Thing(2) };
        ref object slot = ref Unsafe.As<Thing?, object>(ref p.Left);
        slot = p.Right!;
        p.Right!.N = 20;
        Console.WriteLine(p.Left!.N + " " + (ReferenceEquals(p.Left, p.Right) ? "same" : "different"));
    }
}
