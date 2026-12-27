using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;

namespace Canopy.Cpu;

/// <summary>
/// Finds which first numbers lead to which last ones through one in the middle, each pair once. All that one first number leads to is
/// found together, as a bit for each last one. So a pair that many middle ones lead to is never stored more than once. A middle one that
/// leads to many has its own row of bits, and those rows are taken together many bits at a time, without looking at what is in them. Where a first number leads to few,
/// they are put in order instead. Either way the pairs come in the order of their first numbers and then of their last ones, as numbers without a sign.
/// </summary>
/// <param name="firstStarts">Where the middle ones of each first number begin.</param>
/// <param name="lastStarts">Where the last ones of each middle one begin.</param>
/// <param name="lasts">How many last numbers there could be.</param>
/// <param name="names">What each first number stands for, if that is not the number itself.</param>
sealed unsafe class Composition(int[] firstStarts, int[] middles, int[] lastStarts, int[] ends, int firsts, int middleCount, long lasts, int[]? names, Workers workers)
{
    const int Line = 8;

    /// <summary>How many words of 64 bits a row of bits has. They are whole lines.</summary>
    readonly int words = (int)((lasts + 511) / 512 * Line);

    /// <summary>Whether a core has the memory for such a row.</summary>
    readonly bool hasBits = lasts <= int.MaxValue / 2;

    /// <summary>The row of bits of each middle one that has one, or -1.</summary>
    int[] rows = [];
    ulong[] bits = [];

    int CountOf(int middle) => lastStarts[middle + 1] - lastStarts[middle];

    /// <summary>Makes the rows of bits. There are no more than are as large as a few words for each pair that goes in, and what fits in the last cache.</summary>
    void MakeRows(int pairs)
    {
        // A row of bits is read about as quickly as one of 512 bits is set.
        rows = new int[middleCount];
        if (!hasBits)
        {
            Array.Fill(rows, -1);
            return;
        }

        var many = Math.Max(lasts / 512, 16);
        while (true)
        {
            var most = many;
            var count = Enumerable.Range(0, middleCount).Count(m => CountOf(m) > most);
            if ((long)count * words * sizeof(ulong) <= Math.Max(8L * pairs, Sorting.LastCache / 4)) break;
            many *= 2;
        }

        var made = 0;
        for (var m = 0; m < middleCount; m++) rows[m] = CountOf(m) > many ? made++ : -1;
        bits = new ulong[(long)made * words];
        workers.For(middleCount, (_, from, to) =>
        {
            for (var m = from; m < to; m++)
            {
                if (rows[m] < 0) continue;
                var row = bits.AsSpan(checked(rows[m] * words), words);
                for (var i = lastStarts[m]; i < lastStarts[m + 1]; i++) row[ends[i] >> 6] |= 1ul << ends[i];
            }
        });
    }

    /// <summary>Finds all pairs, in parts whose pairs are in order.</summary>
    /// <param name="make">Makes room for so many pairs.</param>
    public CpuRows[] All(Func<int, CpuRows> make, uint leastFirst, uint leastLast)
    {
        // Each part has about as much to look at as every other one.
        var before = new long[firsts + 1];
        for (var f = 0; f < firsts; f++)
        {
            var work = 0L;
            for (var i = firstStarts[f]; i < firstStarts[f + 1]; i++) work += CountOf(middles[i]);
            before[f + 1] = before[f] + work;
        }

        MakeRows(lastStarts[middleCount]);
        var parts = (int)Math.Min(workers.PartsOf((int)Math.Min(before[firsts], int.MaxValue)), Math.Max(firsts, 1));
        var made = new CpuRows[parts];
        workers.Each(parts, part =>
        {
            var (from, to) = (From(part), From(part + 1));
            Some(from, to, made[part] = make((int)Math.Min(Math.Min(before[to] - before[from], (to - from) * (double)lasts) + Line * 64 + Vector512<int>.Count, Array.MaxLength / 2)), before, leastFirst, leastLast);
        });
        return made;

        int From(int part)
        {
            if (part == parts) return firsts;
            var at = Array.BinarySearch(before, 0, firsts + 1, before[firsts] * part / parts);
            return Math.Min(at < 0 ? ~at : at, firsts);
        }
    }

    void Some(int from, int to, CpuRows made, long[] before, uint leastFirst, uint leastLast)
    {
        var Few = workers.Bounds.CompositionFew;
        var (own, found) = (Array.Empty<ulong>(), new int[256]);
        var (firstColumn, lastColumn, count) = (made.Narrow(0), made.Narrow(1), 0);
        void Room(int more)
        {
            if (count <= made.Size - more) return;
            made.Grow(count, more);
            (firstColumn, lastColumn) = (made.Narrow(0), made.Narrow(1));
        }

        for (var f = from; f < to; f++)
        {
            var work = before[f + 1] - before[f];
            if (work == 0) continue;
            var first = (int)((uint)(names is null ? f : names[f]) + leastFirst);

            // Few are put in order. Looking for bits takes as long as there could be any.
            if (work <= Math.Max(Few, words / 128) || !hasBits)
            {
                if (found.Length < work) found = new int[2 * work];
                var n = 0;
                for (var i = firstStarts[f]; i < firstStarts[f + 1]; i++)
                    for (var j = lastStarts[middles[i]]; j < lastStarts[middles[i] + 1]; j++) found[n++] = ends[j];
                MemoryMarshal.Cast<int, uint>(found.AsSpan(0, n)).Sort();
                Room(n);
                for (var i = 0; i < n; i++)
                {
                    (firstColumn[count], lastColumn[count]) = (first, (int)((uint)found[i] + leastLast));
                    count += i + 1 < n && found[i + 1] == found[i] ? 0 : 1;
                }

                continue;
            }

            if (own.Length == 0) own = new ulong[words];
            for (var i = firstStarts[f]; i < firstStarts[f + 1]; i++)
            {
                var middle = middles[i];
                if (rows[middle] >= 0) AddRow(own, bits.AsSpan(rows[middle] * words, words));
                else
                    for (var j = lastStarts[middle]; j < lastStarts[middle + 1]; j++) own[ends[j] >> 6] |= 1ul << ends[j];
            }

            for (var w = 0; w < own.Length; w += Line)
            {
                if (Vector512.LoadUnsafe(ref own[w]) == Vector512<ulong>.Zero) continue;
                Room(Line * 64 + Vector512<int>.Count);
                for (var k = w; k < w + Line; k++)
                {
                    count = Compacting.Unpack(own[k], 64 * k + (int)leastLast, first, firstColumn, lastColumn, count);
                    own[k] = 0;
                }
            }
        }

        made.Count = count;
    }

    static void AddRow(ulong[] to, ReadOnlySpan<ulong> row)
    {
        var all = MemoryMarshal.Cast<ulong, Vector<ulong>>(to.AsSpan());
        var more = MemoryMarshal.Cast<ulong, Vector<ulong>>(row);
        for (var i = 0; i < all.Length && i < more.Length; i++) all[i] |= more[i];
    }
}
