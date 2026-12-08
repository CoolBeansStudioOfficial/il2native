// Loop loads (Opt/LoopLoads.cs): in an innermost loop that writes nothing to memory, a load from a fixed address (a field
// of an object the loop does not assign) is the same on every turn and is done once, before the loop. This loop stores
// to the field it reads (through another parameter naming the same object), so each turn reads it anew.
// IL2NATIVE_LOOP_LOADS_BREAK=1 (the rule broken: the loop's stores not looked at) reads the field once: every turn adds
// to the value it had before the loop.
using System;
using System.Runtime.CompilerServices;

sealed class Box { public int Value; public Box(int v) => Value = v; }

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Accumulate(Box a, Box b, int n)
    {
        // (b is a: the store is to the field the next turn reads)
        for (int i = 1; i <= n; i++) b.Value = a.Value + i;
        return a.Value;
    }

    static void Main()
    {
        var x = new Box(5);
        Console.WriteLine(Accumulate(x, x, 4));
        var y = new Box(100);
        Console.WriteLine(Accumulate(y, y, 10));
    }
}
