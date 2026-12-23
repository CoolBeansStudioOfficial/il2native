using System.Numerics;
using System.Runtime.InteropServices;

namespace Canopy.Cpu;

/// <summary>The keys that a sort left in their order. What comes after it can compare those instead of looking rows up.</summary>
/// <param name="Words">The columns whose words they hold, the first one highest.</param>
/// <param name="Below">How many bits come after each word.</param>
sealed record SortedKeys(int Order, int[] Words, long[] Keys, int[] Below)
{
    /// <summary>What to shift keys by to compare only so many words, or -1 if they do not hold these.</summary>
    public int ShiftFor(int[] words) =>
        words.Length > 0 && words.Length <= Below.Length && words.AsSpan().SequenceEqual(Words.AsSpan(0, words.Length)) && Below[words.Length - 1] < 64
            ? Below[words.Length - 1]
            : -1;
}

/// <summary>
/// The loops of a sort. Several words are packed into one 64-bit key, each with only as many bits as its values need, and
/// with the row's number if that fits too. So a pass over up to 11 bits moves nothing but keys, and there are few passes.
/// </summary>
static unsafe class Sorting
{
    /// <summary>The most bits a pass sorts by. More places than this no longer fit in a core's own cache.</summary>
    public const int MostBits = 11;

    /// <summary>The fewest rows for which passes are faster than comparing keys.</summary>
    public const int FewRows = 256;

    /// <summary>The smallest and the largest of some words.</summary>
    public static (uint Least, uint Most) RangeOf(ReadOnlySpan<int> words)
    {
        var all = MemoryMarshal.Cast<int, uint>(words);
        var (least, most, i) = (uint.MaxValue, 0u, 0);
        if (all.Length >= Vector<uint>.Count)
        {
            var (low, high) = (new Vector<uint>(uint.MaxValue), Vector<uint>.Zero);
            for (; i <= all.Length - Vector<uint>.Count; i += Vector<uint>.Count)
            {
                var some = new Vector<uint>(all[i..]);
                (low, high) = (Vector.Min(low, some), Vector.Max(high, some));
            }

            for (var j = 0; j < Vector<uint>.Count; j++) (least, most) = (Math.Min(least, low[j]), Math.Max(most, high[j]));
        }

        for (; i < all.Length; i++) (least, most) = (Math.Min(least, all[i]), Math.Max(most, all[i]));
        return (least, most);
    }

    /// <summary>Makes room at the end of keys, and puts how far each word is above the least of them there.</summary>
    public static void Append(Span<ulong> keys, ReadOnlySpan<int> words, uint least, int bits)
    {
        var i = 0;
        for (; i <= keys.Length - Vector<uint>.Count; i += Vector<uint>.Count)
        {
            Vector.Widen(Vector.AsVectorUInt32(new Vector<int>(words[i..])) - new Vector<uint>(least), out var first, out var second);
            var one = keys[i..];
            var two = one[Vector<ulong>.Count..];
            (Vector.ShiftLeft(new Vector<ulong>(one), bits) | first).CopyTo(one);
            (Vector.ShiftLeft(new Vector<ulong>(two), bits) | second).CopyTo(two);
        }

        for (; i < keys.Length; i++) keys[i] = keys[i] << bits | ((uint)words[i] - least);
    }

    /// <summary>The same for words that rows look up.</summary>
    public static void Append(Span<ulong> keys, int[] words, ReadOnlySpan<int> order, uint least, int bits)
    {
        for (var i = 0; i < keys.Length; i++) keys[i] = keys[i] << bits | ((uint)words[order[i]] - least);
    }

    public static bool IsSorted(ReadOnlySpan<ulong> keys)
    {
        var i = 1;
        for (; i <= keys.Length - Vector<ulong>.Count; i += Vector<ulong>.Count)
            if (Vector.GreaterThanAny(new Vector<ulong>(keys[(i - 1)..]), new Vector<ulong>(keys[i..])))
                return false;
        for (; i < keys.Length; i++)
            if (keys[i - 1] > keys[i])
                return false;
        return true;
    }

    /// <summary>Whether each number is larger than the one before it.</summary>
    public static bool IsRising(ReadOnlySpan<int> numbers)
    {
        var i = 1;
        for (; i <= numbers.Length - Vector<int>.Count; i += Vector<int>.Count)
            if (Vector.GreaterThanOrEqualAny(new Vector<int>(numbers[(i - 1)..]), new Vector<int>(numbers[i..])))
                return false;
        for (; i < numbers.Length; i++)
            if (numbers[i - 1] >= numbers[i])
                return false;
        return true;
    }

    public static void Count(long[] keys, int from, int to, int shift, Span<int> places)
    {
        var mask = (ulong)places.Length - 1;
        fixed (long* key = keys)
        fixed (int* place = places)
            for (var i = from; i < to; i++) place[(ulong)key[i] >> shift & mask]++;
    }

    public static void Move(long[] keys, int from, int to, int shift, Span<int> places, long[] target)
    {
        var mask = (ulong)places.Length - 1;
        fixed (long* key = keys, result = target)
        fixed (int* place = places)
            for (var i = from; i < to; i++) result[place[(ulong)key[i] >> shift & mask]++] = key[i];
    }

    /// <summary>The same with rows that did not fit in the keys.</summary>
    public static void Move(long[] keys, int[] rows, int from, int to, int shift, Span<int> places, long[] target, int[] targetRows)
    {
        var mask = (ulong)places.Length - 1;
        fixed (long* key = keys, result = target)
        fixed (int* place = places, row = rows, resultRow = targetRows)
            for (var i = from; i < to; i++)
            {
                var at = place[(ulong)key[i] >> shift & mask]++;
                (result[at], resultRow[at]) = (key[i], row[i]);
            }
    }

    /// <summary>How many keys differ from the one before them in what is left of them after a shift. The first one of all does.</summary>
    public static int CountGroups(ReadOnlySpan<ulong> keys, int from, int to, int shift)
    {
        var (count, i) = (0, from);
        if (i == 0 && i < to) (count, i) = (1, 1);
        var equal = Vector<ulong>.Zero;
        var first = i;
        for (; i <= to - Vector<ulong>.Count; i += Vector<ulong>.Count)
            equal -= Vector.Equals(Vector.ShiftRightLogical(new Vector<ulong>(keys[(i - 1)..]) ^ new Vector<ulong>(keys[i..]), shift), Vector<ulong>.Zero);
        count += i - first - (int)Vector.Sum(equal);
        for (; i < to; i++) count += (keys[i - 1] ^ keys[i]) >> shift == 0 ? 0 : 1;
        return count;
    }

    /// <summary>Writes where those keys are.</summary>
    /// <param name="at">Where to write the first one, and where to stop.</param>
    public static void FindGroups(ReadOnlySpan<ulong> keys, int from, int shift, int[] starts, int at, int end)
    {
        if (from == 0 && at < end) (starts[at++], from) = (0, 1);
        for (var i = from; at < end; i++)
        {
            starts[at] = i;
            at += (keys[i - 1] ^ keys[i]) >> shift == 0 ? 0 : 1;
        }
    }

    /// <summary>The same for rows that are next to each other and equal in some words.</summary>
    public static int CountGroups(int[][] words, int from, int to)
    {
        var (count, i) = (0, from);
        if (i == 0 && i < to) (count, i) = (1, 1);
        var (equal, first) = (Vector<int>.Zero, i);
        for (; i <= to - Vector<int>.Count; i += Vector<int>.Count)
        {
            var same = Vector<int>.AllBitsSet;
            foreach (var word in words) same &= Vector.Equals(new Vector<int>(word, i - 1), new Vector<int>(word, i));
            equal -= same;
        }

        count += i - first - Vector.Sum(equal);
        for (; i < to; i++) count += Differs(words, i);
        return count;
    }

    public static void FindGroups(int[][] words, int from, int[] starts, int at, int end)
    {
        if (from == 0 && at < end) (starts[at++], from) = (0, 1);
        if (words is [var only])
        {
            for (var i = from; at < end; i++)
            {
                starts[at] = i;
                at += only[i] == only[i - 1] ? 0 : 1;
            }

            return;
        }

        for (var i = from; at < end; i++)
        {
            starts[at] = i;
            at += Differs(words, i);
        }
    }

    static int Differs(int[][] words, int row)
    {
        var bits = 0;
        foreach (var word in words) bits |= word[row] ^ word[row - 1];
        return bits == 0 ? 0 : 1;
    }
}
