// Replaceable keep (Memory/Plan.cs, Replaceable): an address into an object read from a field its holder may write again
// outlives the holder's hold on it. CollectionsMarshal.AsSpan(list) points into list._items, which the Add below
// replaces and lets go while the span is still used; under .NET the span keeps the old array, here AsSpan hands it to
// its caller in a keeper.
// IL2NATIVE_REPLACEABLE_KEEP_BREAK=1 (the rule broken: no read taken as replaceable, for the keeper and the caller's reload)
// gives no keeper: the old array is freed at the Add and the span reads freed memory (reused in the shipped build,
// poisoned in the checked one).
// It also pins a miscompile: the redundant-load pass made the inlined Add's read of _items stand for the caller's reload,
// which the plan made again afterwards drops (a NullReferenceException).
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Sum(int start)
    {
        var list = new List<int>(2) { start, start + 1 };
        Span<int> span = CollectionsMarshal.AsSpan(list);
        list.Add(start + 2);
        var junk = new List<int[]>();
        for (int i = 0; i < 8; i++) junk.Add(new int[2] { -1, -1 });
        return span[0] * 1000 + span[1] + junk.Count * 0;
    }

    static void Main()
    {
        for (int i = 1; i <= 3; i++) Console.WriteLine(Sum(i * 10));
    }
}
