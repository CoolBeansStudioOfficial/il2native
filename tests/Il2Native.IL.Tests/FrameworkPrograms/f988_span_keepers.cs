// Span keepers (Memory/Idioms.cs, SpanKeepers): a span variable over an array made in a loop holds no count; the array's
// count is its node's, one value for every iteration's array, so the array of the iteration before would be let go where
// the next is made, before the copy that still reads it through the span (Number.NumberToStringFormat grows its group
// buffer so). The rule keeps each such array in a variable of its own until the span names the next.
// IL2NATIVE_SPAN_KEEPERS_BREAK=1 (the rule broken: no keeper) copies out of a freed array: the sums differ (poisoned in
// the checked build, reused in the shipped one).
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Grow(int count)
    {
        Span<int> d = stackalloc int[2];
        int n = 0;
        for (int i = 0; i < count; i++)
        {
            if (n == d.Length)
            {
                var bigger = new int[2 * d.Length];
                d.CopyTo(bigger);
                d = bigger;
                var junk = new int[d.Length / 2];
                for (int j = 0; j < junk.Length; j++) junk[j] = -1;
            }
            d[n++] = i * 7 + 1;
        }
        long sum = 0;
        for (int i = 0; i < n; i++) sum = sum * 31 + d[i];
        return sum;
    }

    static void Main()
    {
        foreach (var c in new[] { 3, 9, 40 }) Console.WriteLine(Grow(c));
    }
}
