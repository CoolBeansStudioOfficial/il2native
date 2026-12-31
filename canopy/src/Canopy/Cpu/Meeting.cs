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
///
/// Where rows are only counted, a meeting is often the one before with one list changed, because the others depend only on variables that are
/// still the same: the lists of a row, while the rows of an inner loop go by. What these have in common is then found once and marked in an
/// array that has a place for each value in its range, with how many tuples of them have it. The list that changes only looks up its values
/// there, a step for each, as a loop by hand does that marks the neighbours of a vertex.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed class Meeting(int sides)
{
    /// <summary>One list: what its rows have, where it begins, where the rows with the value at hand are, and where the list ends.</summary>
    struct List
    {
        public int[] Values;
        public int Start, From, To, End;

        /// <summary>Whether it is the list that was given the time before.</summary>
        public bool Stays;
    }

    readonly List[] lists = new List[sides];

    // What the lists that stay have in common: for each value from the lowest on how many tuples of them have it, where that is not nothing, and
    // which list was left out. Nothing is marked if that is -1.
    int[] marks = GC.AllocateArray<int>(1, true), marked = [];
    uint lowest;
    int markedCount, leftOut = -1, size;

    // How many rows the list that looks may have at most for the marks to be used.
    long most;

    /// <summary>The most places that marks have, as they are more than a cache holds beyond that, and how many places there may be for each row.</summary>
    const int MostPlaces = 1 << 21, PlacesPerRow = 64, FewPlaces = 1 << 16;

    /// <summary>
    /// Lists of about the same length are compared so many rows against so many at once, and a list much longer than the other is skipped
    /// through: so is one that changes and is so many times as long as those that stay, rather than looked up row by row.
    /// </summary>
    const int Longer = 16;

    /// <summary>Gives a list: what the rows from start to before end have, in that order.</summary>
    public void Side(int side, int[] values, int start, int end)
    {
        ref var list = ref lists[side];
        list.Stays = list.Values == values && list.Start == start && list.End == end;
        if (!list.Stays && side != leftOut) leftOut = -1;
        (list.Values, list.Start, list.From, list.To, list.End) = (values, start, start, start, end);
    }

    /// <summary>Where the rows of a list with the value found are.</summary>
    public int From(int side) => lists[side].From;

    /// <summary>After the last of them.</summary>
    public int To(int side) => lists[side].To;

    /// <summary>Goes to the next value that all lists have. There is none left if this is false.</summary>
    public bool Next() => lists.Length == 2 ? NextOfTwo() : NextOfAll();

    /// <summary>How many tuples there are of one row from each list with the same value, over all values that all have.</summary>
    public long Count() => Marked(out var found) ? found : Met();

    // Where the kernel knows which lists stay while one changes, it keeps them before the loop over the rows that change it, and then gives only
    // the list that changes and asks for the count.

    /// <summary>
    /// Gives a list that stays. If it is the one of the row before, what is marked stays too. Then the lists that change may also be some that were looked up already, as many ways of two
    /// links lead to one vertex: so what they had in common with what is marked is remembered, and they are looked up once for each list that stays. That is what a sum over the
    /// variable between them, made first, would save (Abo Khamis, Ngo and Rudra, "FAQ: Questions Asked Frequently", PODS 2016), and stores no pairs.
    /// </summary>
    public void Keep(int side, int[] values, int start, int end)
    {
        Side(side, values, start, end);
        if (lists[side].Stays)
        {
            (hasStayed, remembers) = (true, true);
            return;
        }

        // Where the last list did not stay, this one is not expected to.
        (leftOut, remembers, hasStayed) = (-1, hasStayed, false);
        turn++;
    }

    // The lists that were looked up while those that stay did, by where they begin: in which turn that was, and what was found.
    struct Seen
    {
        public int Start, End, Turn, Found;
    }

    /// <summary>How many lists are remembered. On R-MAT graphs of 8,192 vertices 4,096 of them and 65,536 took as long.</summary>
    const int SeenBits = 12;

    Seen[] seen = [];
    int turn;
    bool hasStayed, remembers;

    long LookedOnce(int[] values, int start, int end)
    {
        if (seen.Length == 0) seen = new Seen[1 << SeenBits];
        ref var one = ref seen[(uint)start * 0x9E3779B1u >> 32 - SeenBits];
        if (one.Start == start && one.End == end && one.Turn == turn) return one.Found;
        var found = Looked(values, start, end);
        one = new() { Start = start, End = end, Turn = turn, Found = (int)found };
        return found;
    }

    /// <summary>The count of the lists that are kept and one more, which the number says.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public long Look(int side, int[] values, int start, int end) => leftOut == side && end - start <= most ? remembers && end - start >= Vector256<int>.Count ? LookedOnce(values, start, end) : Looked(values, start, end) : LookAnew(side, values, start, end);

    long LookAnew(int side, int[] values, int start, int end)
    {
        Side(side, values, start, end);
        var shortest = int.MaxValue;
        for (var i = 0; i < lists.Length; i++)
        {
            ref var list = ref lists[i];
            (list.From, list.To) = (list.Start, list.Start);
            if (i != side) shortest = Math.Min(shortest, list.End - list.Start);
        }

        if (shortest == 0) return 0;
        if (end - start > Longer * (long)shortest || (leftOut != side && !Mark(side))) return Met();
        return end - start > most ? Met() : Looked(values, start, end);
    }

    /// <summary>
    /// Adds up what is marked at the values of some rows. A value outside the range is looked up at the place after it, which is always empty,
    /// so that there is no branch to guess, and eight rows are looked up at once where the processor can gather.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    unsafe long Looked(int[] values, int at, int end)
    {
        var (first, places) = (lowest, (uint)size);
        var sum = 0L;
        var table = (int*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(marks));
        {
            if (Avx2.IsSupported && end - at >= Vector256<int>.Count)
            {
                var (lows, last) = (Vector256.Create(first), Vector256.Create(places));
                ref var start = ref MemoryMarshal.GetArrayDataReference(values);
                // What is added up stays within 32 bits, since a list that could take it beyond is not looked up here.
                var found = Vector256<int>.Zero;
                for (; at <= end - Vector256<int>.Count; at += Vector256<int>.Count)
                {
                    var place = Vector256.Min(Vector256.LoadUnsafe(ref start, (nuint)at).AsUInt32() - lows, last);
                    found += Avx2.GatherVector256(table, place.AsInt32(), sizeof(int));
                }

                sum = Vector256.Sum(found);
            }

            for (; at < end; at++) sum += table[Math.Min(At(values, at) - first, places)];
        }

        return sum;
    }

    /// <summary>Counts with marks if all lists but one are those of the time before, and that one is not much longer than they are.</summary>
    bool Marked(out long found)
    {
        found = 0;
        var changing = -1;
        for (var i = 0; i < lists.Length; i++)
        {
            if (lists[i].Stays) continue;
            if (changing >= 0) return false;
            changing = i;
        }

        // Where all stay, the one that was left out last time is as good as any.
        if (changing < 0) changing = Math.Max(leftOut, 0);
        ref var list = ref lists[changing];
        var shortest = int.MaxValue;
        for (var i = 0; i < lists.Length; i++)
            if (i != changing) shortest = Math.Min(shortest, lists[i].End - lists[i].Start);
        if (shortest == 0) return true;
        if (list.End - list.Start > Longer * (long)shortest || (leftOut != changing && !Mark(changing))) return false;
        if (list.End - list.Start > most) return false;
        found = Looked(list.Values, list.Start, list.End);
        return true;
    }

    /// <summary>Marks what all lists but one have in common, if the range of their values is not too wide for that.</summary>
    bool Mark(int changing)
    {
        if (!Marking(changing)) return false;
        var (shortest, highest) = (int.MaxValue, 1);
        for (var i = 0; i < lists.Length; i++)
            if (i != changing) shortest = Math.Min(shortest, lists[i].End - lists[i].Start);
        for (var i = 0; i < markedCount; i++) highest = Math.Max(highest, marks[marked[i]]);
        most = Math.Min(Longer * (long)shortest, int.MaxValue / highest);
        return true;
    }

    bool Marking(int changing)
    {
        for (var i = 0; i < markedCount; i++) marks[marked[i]] = 0;
        (markedCount, leftOut) = (0, -1);

        // Common values lie between the highest first one and the lowest last one.
        var (low, high, rows) = (0u, uint.MaxValue, int.MaxValue);
        for (var i = 0; i < lists.Length; i++)
        {
            ref var list = ref lists[i];
            if (i == changing) continue;
            (low, high, rows) = (Math.Max(low, At(list.Values, list.Start)), Math.Min(high, At(list.Values, list.End - 1)), Math.Min(rows, list.End - list.Start));
        }

        (lowest, size) = (low, 0);
        if (low <= high)
        {
            var range = (long)high - low + 1;
            if (range > Math.Min(Math.Max(FewPlaces, PlacesPerRow * (long)rows), MostPlaces)) return false;
            if (range >= marks.Length) marks = GC.AllocateArray<int>((int)BitOperations.RoundUpToPowerOf2((ulong)range + 1), true);
            if (rows > marked.Length) marked = new int[BitOperations.RoundUpToPowerOf2((uint)rows)];
            size = (int)range;
            if (lists.Length == 2)
            {
                MarkOne(changing ^ 1);
                leftOut = changing;
                return true;
            }

            // The lists that stay are met as any are: the first says what may be in all, and each other goes to it.
            var first = changing == 0 ? 1 : 0;
            Span<int> at = lists.Length <= 8 ? stackalloc int[8] : new int[lists.Length];
            for (var i = 0; i < lists.Length; i++) at[i] = lists[i].Start;
            while (at[first] < lists[first].End)
            {
                var target = At(lists[first].Values, at[first]);
                if (target > high) break;
                var (tuples, above, isInAll) = (1L, target, true);
                for (var i = 0; i < lists.Length && isInAll; i++)
                {
                    if (i == changing) continue;
                    var (values, end, from) = (lists[i].Values, lists[i].End, at[i]);
                    if (At(values, from) < target && (from = Skip(values, from, end, target)) >= end) goto done;
                    var to = from;
                    while (to < end && At(values, to) == target) to++;
                    at[i] = from;
                    if (to == from) (isInAll, above) = (false, At(values, from));
                    else (tuples, at[i]) = (tuples * (to - from), to);
                }

                if (!isInAll) at[first] = at[first] < lists[first].End && At(lists[first].Values, at[first]) < above ? Skip(lists[first].Values, at[first], lists[first].End, above) : at[first];
                else if (target >= low)
                {
                    if (tuples > int.MaxValue) return false;
                    var place = (int)(target - low);
                    (marks[place], marked[markedCount++]) = ((int)tuples, place);
                }
            }
        }

    done:
        leftOut = changing;
        return true;
    }

    /// <summary>Marks the values of one list, which are all there is to have in common where one other list changes.</summary>
    void MarkOne(int side)
    {
        ref var list = ref lists[side];
        for (var at = list.Start; at < list.End; at++)
        {
            var place = (int)(At(list.Values, at) - lowest);
            if (marks[place]++ == 0) marked[markedCount++] = place;
        }
    }

    long Met()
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
