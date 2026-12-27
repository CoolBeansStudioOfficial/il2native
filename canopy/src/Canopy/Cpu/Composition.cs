using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;

namespace Canopy.Cpu;

/// <summary>
/// Finds which first numbers lead to which last ones through one in the middle, each pair once. All that one first number leads to is
/// found together, as a bit for each last one. So a pair that many middle ones lead to is never stored more than once. A middle one that
/// leads to many has its own row of bits, and those rows are taken together many bits at a time, without looking at what is in them. Where a first number leads to few,
/// they are put in order instead. Either way the pairs come in the order of their first numbers and then of their last ones, as numbers without a sign.
/// </summary>
/// <remarks>
/// With totals this is the product of two sparse matrices, a row at a time (Gustavson, "Two Fast Algorithms for Sparse Matrices", 1978): each last number has a place
/// for its total, which is cleared as it is given out.
/// </remarks>
/// <param name="firstStarts">Where the middle ones of each first number begin.</param>
/// <param name="lastStarts">Where the last ones of each middle one begin.</param>
/// <param name="lasts">How many last numbers there could be.</param>
/// <param name="names">What each first number stands for, if that is not the number itself.</param>
/// <param name="meeting">How many pairs there are if each counts as often as it is found.</param>
/// <param name="longest">The most last ones that a middle one of a first number has.</param>
sealed unsafe class Composition(int[] firstStarts, int[] middles, int[] lastStarts, int[] ends, int firsts, int middleCount, long lasts, int[]? names, long meeting, int longest, Workers workers)
{
    const int Line = 8;

    /// <summary>What is added up for each pair, or null if only the pairs are wanted.</summary>
    public Totals? Sums { get; init; }

    /// <param name="From">What each middle one of a first number adds, as numbers of 32 or 64 bits, or null for 1.</param>
    /// <param name="To">What that is multiplied by for each last one, in the same way.</param>
    public sealed record Totals(Array? From, Array? To, long Each, bool IsWide);

    interface IAmounts
    {
        long At(int i);
    }

    readonly struct One : IAmounts
    {
        public long At(int i) => 1;
    }

    readonly struct Narrow(int[] amounts) : IAmounts
    {
        public long At(int i) => amounts[i];
    }

    readonly struct Wide(long[] amounts) : IAmounts
    {
        public long At(int i) => amounts[i];
    }

    /// <summary>Up to so many are put in order by hand, which takes less than a call that does it.</summary>
    const int Inserted = 8;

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
        if (Sums is not null || !hasBits || longest <= Math.Max(lasts / 512, 16)) return;
        rows = new int[middleCount];

        // How many have more than so many, twice as many, four times as many and so on.
        var many = Math.Max(lasts / 512, 16);
        var parted = new int[workers.PartsOf(middleCount)][];
        workers.For(middleCount, (part, from, to) =>
        {
            var own = parted[part] = new int[33];
            for (var m = from; m < to; m++)
                if (CountOf(m) is var count && count > many) own[BitOperations.Log2((ulong)((count - 1) / many))]++;
        });
        var having = new int[33];
        for (var k = 32; k >= 0; k--) having[k] = parted.Sum(p => p[k]) + (k < 32 ? having[k + 1] : 0);
        var level = 0;
        while ((long)having[level] * words * sizeof(ulong) > Math.Max(8L * pairs, Sorting.LastCache / 4)) level++;
        many <<= level;
        if (having[level] == 0)
        {
            rows = [];
            return;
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
        MakeRows(lastStarts[middleCount]);
        if (workers.PartsOf((int)Math.Min(meeting, int.MaxValue)) == 1 || firsts < 2)
        {
            var only = make((int)Math.Min(Math.Min(meeting, firsts * (double)lasts) + Line * 64 + Vector512<int>.Count, Array.MaxLength / 2));
            Some(0, firsts, only, null, leastFirst, leastLast);
            return [only];
        }

        // Each part has about as much to look at as every other one.
        var before = new long[firsts + 1];
        var sums = new long[workers.PartsOf(firsts)];
        workers.For(firsts, (part, from, to) =>
        {
            var work = 0L;
            for (var f = from; f < to; f++)
            {
                for (var i = firstStarts[f]; i < firstStarts[f + 1]; i++) work += CountOf(middles[i]);
                before[f + 1] = work;
            }

            sums[part] = work;
        });
        Workers.Accumulate(sums);
        workers.For(firsts, (part, from, to) =>
        {
            for (var f = from; f < to; f++) before[f + 1] += sums[part];
        });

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

    void Some(int from, int to, CpuRows made, long[]? before, uint leastFirst, uint leastLast)
    {
        if (Sums is { } sums)
        {
            if (sums.From is int[] narrow) With(new Narrow(narrow));
            else if (sums.From is long[] wide) With(new Wide(wide));
            else With(new One());
            return;

            void With<F>(F amounts) where F : struct, IAmounts
            {
                if (sums.To is int[] narrow) Summed(from, to, made, before, leastFirst, leastLast, sums, amounts, new Narrow(narrow));
                else if (sums.To is long[] wide) Summed(from, to, made, before, leastFirst, leastLast, sums, amounts, new Wide(wide));
                else Summed(from, to, made, before, leastFirst, leastLast, sums, amounts, new One());
            }
        }

        var Few = workers.Bounds.CompositionFew;
        var (own, filled, found) = (Array.Empty<ulong>(), Array.Empty<ulong>(), new int[256]);
        var (firstColumn, lastColumn, count) = (made.Narrow(0), made.Narrow(1), 0);
        void Room(int more)
        {
            if (count <= made.Size - more) return;
            made.Grow(count, more);
            (firstColumn, lastColumn) = (made.Narrow(0), made.Narrow(1));
        }

        for (var f = from; f < to; f++)
        {
            var work = 0L;
            if (before is not null) work = before[f + 1] - before[f];
            else
                for (var i = firstStarts[f]; i < firstStarts[f + 1]; i++) work += CountOf(middles[i]);
            if (work == 0) continue;
            var first = (int)((uint)(names is null ? f : names[f]) + leastFirst);

            // Few are put in order. Others get a bit each, and each line of bits that has any gets one too, so that looking for them takes little more than there are.
            if (work <= Math.Max(Few, words / 8192) || !hasBits)
            {
                if (found.Length < work) found = new int[2 * work];
                var n = 0;
                for (var i = firstStarts[f]; i < firstStarts[f + 1]; i++)
                    for (var j = lastStarts[middles[i]]; j < lastStarts[middles[i] + 1]; j++) found[n++] = ends[j];
                if (n > Inserted) MemoryMarshal.Cast<int, uint>(found.AsSpan(0, n)).Sort();
                else
                    for (var i = 1; i < n; i++)
                    {
                        var (one, at) = (found[i], i);
                        for (; at > 0 && (uint)found[at - 1] > (uint)one; at--) found[at] = found[at - 1];
                        found[at] = one;
                    }

                if (count > made.Size - n) Room(n);
                for (var i = 0; i < n; i++)
                {
                    (firstColumn[count], lastColumn[count]) = (first, (int)((uint)found[i] + leastLast));
                    count += i + 1 < n && found[i + 1] == found[i] ? 0 : 1;
                }

                continue;
            }

            if (own.Length == 0) (own, filled) = (new ulong[words], new ulong[words / Line / 64 + 1]);
            for (var i = firstStarts[f]; i < firstStarts[f + 1]; i++)
            {
                var middle = middles[i];
                if (rows.Length > 0 && rows[middle] >= 0)
                {
                    AddRow(own, bits.AsSpan(rows[middle] * words, words));
                    filled.AsSpan().Fill(ulong.MaxValue);
                }
                else
                    for (var j = lastStarts[middle]; j < lastStarts[middle + 1]; j++)
                    {
                        var end = ends[j];
                        own[end >> 6] |= 1ul << end;
                        filled[end >> 15] |= 1ul << (end >> 9);
                    }
            }

            for (var at = 0; at < filled.Length; at++)
            {
                for (var lines = filled[at]; lines != 0; lines &= lines - 1)
                {
                    var w = (64 * at + BitOperations.TrailingZeroCount(lines)) * Line;
                    if (w >= own.Length) break;
                    if (Vector512.LoadUnsafe(ref own[w]) == Vector512<ulong>.Zero) continue;
                    Room(Line * 64 + Vector512<int>.Count);
                    for (var k = w; k < w + Line; k++)
                    {
                        if (own[k] == 0) continue;
                        count = Compacting.Unpack(own[k], 64 * k + (int)leastLast, first, firstColumn, lastColumn, count);
                        own[k] = 0;
                    }
                }

                filled[at] = 0;
            }
        }

        made.Count = count;
    }

    /// <summary>The same with a total for each pair.</summary>
    void Summed<F, T>(int from, int to, CpuRows made, long[]? before, uint leastFirst, uint leastLast, Totals sums, F fromAmounts, T toAmounts) where F : struct, IAmounts where T : struct, IAmounts
    {
        // A core has a place for each last number where there are not many more of these than pairs that it finds. Otherwise what a first one leads to is sorted.
        const int Always = 1 << 20;
        var hasPlaces = lasts <= Math.Min(int.MaxValue / 2, Math.Max(Always, before is null ? meeting : before[to] - before[from]));
        var (own, filled, totals) = (Array.Empty<ulong>(), Array.Empty<ulong>(), Array.Empty<long>());
        var (found, adds) = (new uint[256], new long[256]);
        var (firstColumn, lastColumn, count) = (made.Narrow(0), made.Narrow(1), 0);
        var (narrow, wide) = sums.IsWide ? ((int[]?)null, made.Wide(2)) : (made.Narrow(2), null);
        for (var f = from; f < to; f++)
        {
            var work = 0L;
            if (before is not null) work = before[f + 1] - before[f];
            else
                for (var i = firstStarts[f]; i < firstStarts[f + 1]; i++) work += CountOf(middles[i]);
            if (work == 0) continue;
            var first = (int)((uint)(names is null ? f : names[f]) + leastFirst);
            if (work <= workers.Bounds.CompositionFew || !hasPlaces)
            {
                if (found.Length < work) (found, adds) = (new uint[2 * work], new long[2 * work]);
                var n = 0;
                for (var i = firstStarts[f]; i < firstStarts[f + 1]; i++)
                {
                    var amount = sums.Each * fromAmounts.At(i);
                    for (var j = lastStarts[middles[i]]; j < lastStarts[middles[i] + 1]; j++) (found[n], adds[n++]) = ((uint)ends[j], amount * toAmounts.At(j));
                }

                if (n > Inserted) MemoryExtensions.Sort(found.AsSpan(0, n), adds.AsSpan(0, n));
                else
                    for (var i = 1; i < n; i++)
                    {
                        var (one, add, at) = (found[i], adds[i], i);
                        for (; at > 0 && found[at - 1] > one; at--) (found[at], adds[at]) = (found[at - 1], adds[at - 1]);
                        (found[at], adds[at]) = (one, add);
                    }

                Room(n);
                for (var i = 0; i < n; count++)
                {
                    var (last, total) = (found[i], 0L);
                    for (; i < n && found[i] == last; i++) total += adds[i];
                    (firstColumn[count], lastColumn[count]) = (first, (int)(last + leastLast));
                    if (wide is not null) wide[count] = total;
                    else narrow![count] = (int)total;
                }

                continue;
            }

            if (own.Length == 0) (own, filled, totals) = (new ulong[words], new ulong[words / 64 + 1], new long[lasts]);
            for (var i = firstStarts[f]; i < firstStarts[f + 1]; i++)
            {
                // Every last number is below how many there are, so nothing is looked up outside of these.
                var amount = sums.Each * fromAmounts.At(i);
                ref var total = ref MemoryMarshal.GetArrayDataReference(totals);
                ref var bit = ref MemoryMarshal.GetArrayDataReference(own);
                ref var some = ref MemoryMarshal.GetArrayDataReference(filled);
                for (var j = lastStarts[middles[i]]; j < lastStarts[middles[i] + 1]; j++)
                {
                    var end = (nuint)(uint)ends[j];
                    Unsafe.Add(ref total, end) += amount * toAmounts.At(j);
                    Unsafe.Add(ref bit, end >> 6) |= 1ul << (int)end;
                    Unsafe.Add(ref some, end >> 12) |= 1ul << (int)(end >> 6);
                }
            }

            for (var at = 0; at < filled.Length; at++)
            {
                for (var some = filled[at]; some != 0; some &= some - 1)
                {
                    var w = 64 * at + BitOperations.TrailingZeroCount(some);
                    Room(64);
                    for (var word = own[w]; word != 0; word &= word - 1)
                    {
                        var end = 64 * w + BitOperations.TrailingZeroCount(word);
                        (firstColumn[count], lastColumn[count]) = (first, (int)((uint)end + leastLast));
                        if (wide is not null) wide[count] = totals[end];
                        else narrow![count] = (int)totals[end];
                        totals[end] = 0;
                        count++;
                    }

                    own[w] = 0;
                }

                filled[at] = 0;
            }
        }

        made.Count = count;

        void Room(int more)
        {
            if (count <= made.Size - more) return;
            made.Grow(count, more);
            (firstColumn, lastColumn) = (made.Narrow(0), made.Narrow(1));
            if (sums.IsWide) wide = made.Wide(2);
            else narrow = made.Narrow(2);
        }
    }

    static void AddRow(ulong[] to, ReadOnlySpan<ulong> row)
    {
        var all = MemoryMarshal.Cast<ulong, Vector<ulong>>(to.AsSpan());
        var more = MemoryMarshal.Cast<ulong, Vector<ulong>>(row);
        for (var i = 0; i < all.Length && i < more.Length; i++) all[i] |= more[i];
    }
}
