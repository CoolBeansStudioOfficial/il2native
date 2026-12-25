using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Canopy.Cpu;

/// <summary>
/// Meets lists that are each in the order of one value of their rows: gives, one after another, every value that all of them have, and where in
/// each list the rows with it are. Each list is gone along from its beginning and skips what the others do not have by steps that get twice as
/// long, so what it does is at most about as long as the shortest of the lists, times the logarithms of how much longer the others are: the
/// leapfrog join of Veldhuizen (2014), which is worst-case optimal. Values are compared without a sign, as the words that order them are.
/// </summary>
public sealed class Meeting(int sides)
{
    /// <summary>One list: what its rows have, where the rows with the value at hand are, and where the list ends.</summary>
    struct List
    {
        public int[] Values;
        public int From, To, End;
    }

    readonly List[] lists = new List[sides];

    /// <summary>Gives a list: what the rows from start to before end have, in that order.</summary>
    public void Side(int side, int[] values, int start, int end)
    {
        ref var list = ref lists[side];
        (list.Values, list.From, list.To, list.End) = (values, start, start, end);
    }

    /// <summary>Where the rows of a list with the value found are.</summary>
    public int From(int side) => lists[side].From;

    /// <summary>After the last of them.</summary>
    public int To(int side) => lists[side].To;

    /// <summary>Goes to the next value that all lists have. There is none left if this is false.</summary>
    public bool Next() => lists.Length == 2 ? NextOfTwo() : NextOfAll();

    /// <summary>How many tuples there are of one row from each list with the same value, over all values that all have.</summary>
    public long Count()
    {
        if (lists.Length == 2) return CountOfTwo();
        if (lists.Length == 3) return CountOfThree();
        var count = 0L;
        while (Next())
        {
            var found = 1L;
            foreach (ref var list in lists.AsSpan()) found *= list.To - list.From;
            count += found;
        }

        return count;
    }

    /// <summary>Lists of about the same length are compared so many rows against so many at once, and a list much longer than the other is skipped through.</summary>
    const int Longer = 16;

    long CountOfTwo()
    {
        ref var one = ref lists[0];
        ref var other = ref lists[1];
        var (first, second) = (one.Values, other.Values);
        var (i, ends, j, secondEnds) = (one.From, one.End, other.From, other.End);
        var count = 0L;
        var block = Vector256<uint>.Count;
        if (Avx2.IsSupported && ends - i < Longer * (long)(secondEnds - j) && secondEnds - j < Longer * (long)(ends - i))
            count += Blocks(first, second, ref i, ref j, ends, secondEnds);

        while (i < ends && j < secondEnds) count += Step(first, second, ref i, ref j, ends, secondEnds);
        return count;
    }

    /// <summary>
    /// Counts the pairs while both lists have a block of rows left: each row of one block is compared with each of the other, by turning the
    /// other one round its two halves and then with the halves exchanged, and the block with the lower last value is done with. Each row of a
    /// pair that is equal takes one from a count.
    /// </summary>
    static long Blocks(int[] first, int[] second, ref int start, ref int secondStart, int ends, int secondEnds)
    {
        const int Block = 8, Round = 0x39;
        var (i, j) = (start, secondStart);
        var found = Vector256<int>.Zero;
        var count = 0L;
        ref var one = ref MemoryMarshal.GetArrayDataReference(first);
        ref var other = ref MemoryMarshal.GetArrayDataReference(second);
        while (i <= ends - Block && j <= secondEnds - Block)
        {
            var (last, secondLast) = (At(first, i + Block - 1), At(second, j + Block - 1));

            // Rows with the last value may go on in the next block. Then these are counted one value after another.
            if (last == secondLast && ((i + Block < ends && At(first, i + Block) == last) || (j + Block < secondEnds && At(second, j + Block) == last)))
            {
                while (i < ends && j < secondEnds && (At(first, i) <= last || At(second, j) <= last)) count += Step(first, second, ref i, ref j, ends, secondEnds);
                continue;
            }

            var mine = Vector256.LoadUnsafe(ref one, (nuint)i);
            var theirs = Vector256.LoadUnsafe(ref other, (nuint)j);
            var exchanged = Avx2.Permute2x128(theirs, theirs, 1);
            var here = Vector256.Equals(mine, theirs) + Vector256.Equals(mine, exchanged);
            theirs = Avx2.Shuffle(theirs, Round);
            exchanged = Avx2.Shuffle(exchanged, Round);
            here += Vector256.Equals(mine, theirs) + Vector256.Equals(mine, exchanged);
            theirs = Avx2.Shuffle(theirs, Round);
            exchanged = Avx2.Shuffle(exchanged, Round);
            here += Vector256.Equals(mine, theirs) + Vector256.Equals(mine, exchanged);
            theirs = Avx2.Shuffle(theirs, Round);
            exchanged = Avx2.Shuffle(exchanged, Round);
            found += here + Vector256.Equals(mine, theirs) + Vector256.Equals(mine, exchanged);
            if (last <= secondLast) i += Block;
            if (secondLast <= last) j += Block;
        }

        (start, secondStart) = (i, j);
        return count - Vector256.Sum(found);
    }

    long CountOfThree()
    {
        ref var one = ref lists[0];
        ref var other = ref lists[1];
        ref var third = ref lists[2];
        var (first, second, last) = (one.Values, other.Values, third.Values);
        var (i, j, k) = (one.From, other.From, third.From);
        var (ends, secondEnds, lastEnds) = (one.End, other.End, third.End);
        var count = 0L;
        while (i < ends && j < secondEnds && k < lastEnds)
        {
            var (a, b, c) = (At(first, i), At(second, j), At(last, k));
            var most = Math.Max(Math.Max(a, b), c);
            if (a < most) i = Skip(first, i, ends, most);
            else if (b < most) j = Skip(second, j, secondEnds, most);
            else if (c < most) k = Skip(last, k, lastEnds, most);
            else
            {
                var (from, secondFrom, lastFrom) = (i, j, k);
                while (++i < ends && At(first, i) == most)
                {
                }

                while (++j < secondEnds && At(second, j) == most)
                {
                }

                while (++k < lastEnds && At(last, k) == most)
                {
                }

                count += (long)(i - from) * (j - secondFrom) * (k - lastFrom);
            }
        }

        return count;
    }

    /// <summary>Goes past the lower of what two lists have next, or past all rows with a value that both have, and counts the pairs of those.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static long Step(int[] first, int[] second, ref int i, ref int j, int ends, int secondEnds)
    {
        var (a, b) = (At(first, i), At(second, j));
        if (a < b)
        {
            i = Skip(first, i, ends, b);
            return 0;
        }

        if (b < a)
        {
            j = Skip(second, j, secondEnds, a);
            return 0;
        }

        var (from, secondFrom) = (i, j);
        while (++i < ends && At(first, i) == a)
        {
        }

        while (++j < secondEnds && At(second, j) == a)
        {
        }

        return (long)(i - from) * (j - secondFrom);
    }

    bool NextOfTwo()
    {
        ref var one = ref lists[0];
        ref var other = ref lists[1];
        var (first, second) = (one.Values, other.Values);
        var (i, ends, j, secondEnds) = (one.To, one.End, other.To, other.End);
        while (i < ends && j < secondEnds)
        {
            var (a, b) = (At(first, i), At(second, j));
            if (a < b) i = Skip(first, i, ends, b);
            else if (b < a) j = Skip(second, j, secondEnds, a);
            else
            {
                (one.From, other.From) = (i, j);
                while (++i < ends && At(first, i) == a)
                {
                }

                while (++j < secondEnds && At(second, j) == a)
                {
                }

                (one.To, other.To) = (i, j);
                return true;
            }
        }

        return false;
    }

    bool NextOfAll()
    {
        var target = 0u;
        for (var i = 0; i < lists.Length; i++)
        {
            ref var list = ref lists[i];
            if ((list.From = list.To) >= list.End) return false;
            target = Math.Max(target, At(list.Values, list.From));
        }

        // Each list in turn goes to the first value that is not below the largest so far, until all are at one.
        for (var (i, agreed) = (0, 0); agreed < lists.Length; i = i + 1 == lists.Length ? 0 : i + 1)
        {
            ref var list = ref lists[i];
            if (At(list.Values, list.From) < target && (list.From = Skip(list.Values, list.From, list.End, target)) >= list.End) return false;
            var found = At(list.Values, list.From);
            agreed = found == target ? agreed + 1 : 1;
            target = found;
        }

        for (var i = 0; i < lists.Length; i++)
        {
            ref var list = ref lists[i];
            var to = list.From;
            while (++to < list.End && At(list.Values, to) == target)
            {
            }

            list.To = to;
        }

        return true;
    }

    /// <summary>What a list has at a place that is inside it, which the ends of the lists see to.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint At(int[] list, int at) => (uint)Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(list), at);

    /// <summary>The first place after one, whose value is below the target, that has a value which is not, or the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Skip(int[] list, int at, int end, uint target) => ++at >= end || At(list, at) >= target ? at : Leap(list, at, end, target);

    static int Leap(int[] list, int at, int end, uint target)
    {
        var step = 1;
        while (step < end - at && At(list, at + step) < target)
        {
            at += step;
            step <<= 1;
        }

        var (low, high) = (at + 1, step < end - at ? at + step : end);
        while (low < high)
        {
            var middle = (int)((uint)(low + high) >> 1);
            if (At(list, middle) < target) low = middle + 1;
            else high = middle;
        }

        return low;
    }
}
