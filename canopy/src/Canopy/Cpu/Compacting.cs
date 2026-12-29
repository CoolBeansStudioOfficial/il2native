using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Canopy.Cpu;

/// <summary>
/// Puts what is kept of several rows next to each other. Which rows stay cannot be foreseen, so nothing here jumps because of it: every
/// vector is stored whole, and only where the next one goes depends on how many stayed.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class Compacting
{
    /// <summary>For each choice among eight numbers the places of those that are chosen, a byte for each, the first one lowest.</summary>
    static readonly ulong[] Places = [.. Enumerable.Range(0, 256).Select(chosen =>
        Enumerable.Range(0, 8).Where(i => (chosen >> i & 1) != 0).Select((i, at) => (ulong)i << 8 * at).Aggregate(0ul, (a, b) => a | b))];

    /// <summary>Stores the numbers that are kept from a place on. After them, up to a whole vector is overwritten.</summary>
    /// <param name="kept">All ones for a number that is kept, and otherwise zero.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Put(int[] to, int at, Vector<int> values, Vector<int> kept)
    {
        if (Vector<int>.Count == 8 && Avx512F.VL.IsSupported)
        {
            // Into a register first, because some processors take a hundred times as long to do this in memory.
            Avx512F.VL.Compress(Vector256<int>.Zero, kept.AsVector256(), values.AsVector256()).AsVector().CopyTo(to, at);
        }
        else if (Vector<int>.Count == 8 && Avx2.IsSupported)
        {
            var places = Vector128.CreateScalarUnsafe(Places[(int)kept.AsVector256().ExtractMostSignificantBits()]).AsByte();
            Avx2.PermuteVar8x32(values.AsVector256(), Avx2.ConvertToVector256Int32(places)).AsVector().CopyTo(to, at);
        }
        else if (Vector<int>.Count == 16 && Avx512F.IsSupported)
        {
            Avx512F.Compress(Vector512<int>.Zero, kept.AsVector512(), values.AsVector512()).AsVector().CopyTo(to, at);
        }
        else
        {
            for (var i = 0; i < Vector<int>.Count; i++)
            {
                to[at] = values[i];
                at -= kept[i];
            }
        }
    }

    /// <summary>How many are kept.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CountOf(Vector<int> kept) =>
        Vector<int>.Count == 8 ? BitOperations.PopCount(kept.AsVector256().ExtractMostSignificantBits())
        : Vector<int>.Count == 16 ? BitOperations.PopCount((uint)kept.AsVector512().ExtractMostSignificantBits())
        : -Vector.Sum(kept);

    // Totals of several rows at once: each part of a vector has one of its own, and only in the end they become one.

    /// <summary>The values of those that are kept, in twice as many bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<long> Widened(Vector<int> values, Vector<int> kept)
    {
        values &= kept;
        return Vector.WidenLower(values) + Vector.WidenUpper(values);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<int> Lower(Vector<int> least, Vector<int> values, Vector<int> kept) => Vector.Min(least, Vector.ConditionalSelect(kept, values, new Vector<int>(int.MaxValue)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<int> Raise(Vector<int> most, Vector<int> values, Vector<int> kept) => Vector.Max(most, Vector.ConditionalSelect(kept, values, new Vector<int>(int.MinValue)));

    /// <summary>Adds what several rows at once came to, and how many of them counted.</summary>
    public static void Add(ref long sum, ref long made, Vector<long> all, Vector<int> counts)
    {
        sum += Vector.Sum(all);
        made += Vector.Sum(Vector.WidenLower(counts) + Vector.WidenUpper(counts));
    }

    public static void Count(ref long made, Vector<int> counts) => made += Vector.Sum(Vector.WidenLower(counts) + Vector.WidenUpper(counts));

    public static void Lower(ref long least, ref long made, Vector<int> all, Vector<int> counts)
    {
        var more = Vector.Sum(Vector.WidenLower(counts) + Vector.WidenUpper(counts));
        made += more;
        for (var i = 0; i < Vector<int>.Count && more != 0; i++) least = Math.Min(least, all[i]);
    }

    public static void Raise(ref long most, ref long made, Vector<int> all, Vector<int> counts)
    {
        var more = Vector.Sum(Vector.WidenLower(counts) + Vector.WidenUpper(counts));
        made += more;
        for (var i = 0; i < Vector<int>.Count && more != 0; i++) most = Math.Max(most, all[i]);
    }

    /// <summary>Writes the numbers of the rows whose flag is one.</summary>
    /// <param name="at">Where the first one goes.</param>
    /// <param name="end">What comes from here on belongs to others.</param>
    /// <returns>Where the next one would go.</returns>
    internal static int Keep(int[] flags, int from, int to, int[] index, int at, int end)
    {
        var i = from;
        if (Avx512F.IsSupported)
        {
            var rows = Vector512.CreateSequence(from, 1);
            for (; i <= to - Vector512<int>.Count && at <= end - Vector512<int>.Count; i += Vector512<int>.Count)
            {
                var kept = Vector512.GreaterThan(Vector512.Create(flags, i), Vector512<int>.Zero);
                Avx512F.Compress(Vector512<int>.Zero, kept, rows).CopyTo(index, at);
                at += BitOperations.PopCount((uint)kept.ExtractMostSignificantBits());
                rows += Vector512.Create(Vector512<int>.Count);
            }
        }
        else if (Avx2.IsSupported)
        {
            var rows = Vector.CreateSequence(from, 1);
            for (; i <= to - Vector<int>.Count && at <= end - Vector<int>.Count; i += Vector<int>.Count)
            {
                var kept = Vector.GreaterThan(new Vector<int>(flags, i), Vector<int>.Zero);
                Put(index, at, rows, kept);
                at += CountOf(kept);
                rows += new Vector<int>(Vector<int>.Count);
            }
        }

        // Every row is written, and the next one over it if it does not stay.
        for (; i < to && at < end; i++)
        {
            index[at] = i;
            at += flags[i];
        }

        return at;
    }

    /// <summary>Writes the numbers of the rows whose bit is set.</summary>
    /// <param name="end">Where those of the last word end.</param>
    internal static void Unpack(int[] bits, int from, int to, int[] index, int at, int end)
    {
        // One after another is the fastest where hardly any are set, and as many as a word has at once where many are.
        const int Few = 100, Some = 10, Word = 32, AtOnce = 4;
        var i = from;
        if ((long)Few * (end - at) < (long)Word * (to - from))
        {
            for (; at < end; i++)
            {
                if (i <= to - Vector<int>.Count && Vector.EqualsAll(new Vector<int>(bits, i), Vector<int>.Zero))
                {
                    i += Vector<int>.Count - 1;
                    continue;
                }

                for (var word = (uint)bits[i]; word != 0; word &= word - 1) index[at++] = Word * i + BitOperations.TrailingZeroCount(word);
            }

            return;
        }

        var areMany = (long)Some * (end - at) >= (long)Word * (to - from);
        if (areMany && Avx512F.IsSupported)
        {
            var each = Vector512.Create(1, 1 << 1, 1 << 2, 1 << 3, 1 << 4, 1 << 5, 1 << 6, 1 << 7, 1 << 8, 1 << 9, 1 << 10, 1 << 11, 1 << 12, 1 << 13, 1 << 14, 1 << 15);
            for (; i < to && at <= end - Word; i++)
                for (var (rest, first, half) = ((uint)bits[i], Word * i, 0); half < 2; half++, rest >>= Word / 2, first += Word / 2)
                {
                    var kept = Vector512.Equals(Vector512.Create((int)rest) & each, each);
                    Avx512F.Compress(Vector512<int>.Zero, kept, Vector512.CreateSequence(first, 1)).CopyTo(index, at);
                    at += BitOperations.PopCount(rest & 0xFFFF);
                }
        }
        else if (areMany && Avx2.IsSupported)
        {
            for (; i < to && at <= end - Word; i++)
                for (var (rest, first) = ((uint)bits[i], Word * i); rest != 0; rest >>= 8, first += 8)
                {
                    (Vector256.Create(first) + Avx2.ConvertToVector256Int32(Vector128.CreateScalarUnsafe(Places[rest & 0xFF]).AsByte())).CopyTo(index, at);
                    at += BitOperations.PopCount(rest & 0xFF);
                }
        }
        else
        {
            for (; i < to && at <= end - Word; i++)
            {
                var word = (uint)bits[i];
                var own = index.AsSpan(at, Word);
                at += BitOperations.PopCount(word);
                for (var next = 0; word != 0; next += AtOnce)
                    for (var j = next; j < next + AtOnce; j++, word &= word - 1) own[j] = Word * i + BitOperations.TrailingZeroCount(word);
            }
        }

        for (; at < end; i++)
            for (var word = (uint)bits[i]; word != 0; word &= word - 1) index[at++] = Word * i + BitOperations.TrailingZeroCount(word);
    }

    /// <summary>Writes a pair for each bit of a word that is set: always the same first number, and the place of the bit counted from another one.</summary>
    /// <returns>Where the next one would go. There must be room for as many as the word has bits.</returns>
    internal static int Unpack(ulong word, int from, int first, int[] firsts, int[] places, int at)
    {
        const int Some = 6, Half = 16;
        if (Avx512F.IsSupported && BitOperations.PopCount(word) > Some)
        {
            var each = Vector512.Create(1, 1 << 1, 1 << 2, 1 << 3, 1 << 4, 1 << 5, 1 << 6, 1 << 7, 1 << 8, 1 << 9, 1 << 10, 1 << 11, 1 << 12, 1 << 13, 1 << 14, 1 << 15);
            for (; word != 0; word >>= Half, from += Half)
            {
                var part = (int)(word & 0xFFFF);
                var kept = Vector512.Equals(Vector512.Create(part) & each, each);
                Avx512F.Compress(Vector512<int>.Zero, kept, Vector512.CreateSequence(from, 1)).CopyTo(places, at);
                Vector512.Create(first).CopyTo(firsts, at);
                at += BitOperations.PopCount((uint)part);
            }

            return at;
        }

        for (; word != 0; word &= word - 1) (firsts[at], places[at++]) = (first, from + BitOperations.TrailingZeroCount(word));
        return at;
    }
}
