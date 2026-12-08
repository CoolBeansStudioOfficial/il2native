// Static loads (Opt/StaticLoads.cs): a static's slot that nothing the function runs can store is read once before a loop
// instead of on every turn. Step stores Current on every turn, so its slot is not stable and each turn reads it anew.
// IL2NATIVE_STATIC_LOADS_BREAK=1 (the rule broken: every static's slot taken as stable) reads it once before the loop:
// every turn sees the first box.
using System;
using System.Runtime.CompilerServices;

sealed class Box { public int Value; public Box(int v) => Value = v; }

static class P
{
    static Box Current = new Box(1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Step(int turns)
    {
        long sum = 0;
        for (int i = 0; i < turns; i++)
        {
            sum = sum * 10 + Current.Value;
            Current = new Box(Current.Value + 1);
        }
        return sum;
    }

    static void Main()
    {
        Console.WriteLine(Step(5));
        Console.WriteLine(Step(3));
    }
}
