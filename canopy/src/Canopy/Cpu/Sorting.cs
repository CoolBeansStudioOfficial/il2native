using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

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
/// What is best depends on whether the keys fit in the last cache that all cores share, because beyond it each core waits for
/// memory: one alone if it writes to more places than it can keep track of, and several together for how much memory can move.
/// </summary>
static unsafe class Sorting
{
    /// <summary>The most bits a pass sorts by. More places than this no longer fit in a core's own cache.</summary>
    public const int MostBits = 11;

    /// <summary>The same for one core with keys that do not fit in the last cache. With one bit more each pass takes twice as long.</summary>
    public const int MostBitsFar = 10;

    /// <summary>How many bytes the last cache holds, or what is usual if the processor does not say.</summary>
    public static readonly long LastCache = FindCache(0, 32 << 20);

    /// <summary>The same for the second cache of a core.</summary>
    public static readonly long SecondCache = FindCache(2, 512 << 10);

    /// <summary>
    /// How much of the caches a core has for itself while all of them work: its share of the second one or of the last one, whichever is more. Cores of one processor may differ, and a slow one may
    /// share its second cache with others, so what one of them says of that is no more than its share.
    /// </summary>
    public static readonly long OwnCache = Math.Max(FindCache(2, 512 << 10, isShare: true), LastCache / Environment.ProcessorCount);

    /// <summary>The bytes of the largest cache at a level, or at any level for level zero.</summary>
    /// <param name="isShare">Whether it is divided by how many may share it.</param>
    static long FindCache(int level, long usual, bool isShare = false)
    {
        const int Intel = 4, Amd = unchecked((int)0x8000001D);
        var most = 0L;
        if (X86Base.IsSupported)
            foreach (var leaf in (int[])[Intel, Amd])
                for (var i = 0; i < 8 && (uint)X86Base.CpuId(leaf & int.MinValue, 0).Eax >= (uint)leaf; i++)
                {
                    var (kind, sizes, sets, _) = X86Base.CpuId(leaf, i);
                    if ((kind & 31) == 0) break;
                    if (level != 0 && (kind >> 5 & 7) != level) continue;
                    most = Math.Max(most, ((sizes >> 22 & 1023) + 1L) * ((sizes >> 12 & 1023) + 1) * ((sizes & 4095) + 1) * ((uint)sets + 1L) / (isShare ? (kind >> 14 & 4095) + 1 : 1));
                }

        return most > 0 ? most : usual;
    }

    /// <summary>Whether so many keys, and as many places to move them to, are more than the last cache holds.</summary>
    public static bool IsFar(int keys) => 2L * sizeof(long) * keys > LastCache;

    /// <summary>The smallest and the largest of some words.</summary>
    public static (uint Least, uint Most) RangeOf(ReadOnlySpan<int> words, uint flip = 0)
    {
        var all = MemoryMarshal.Cast<int, uint>(words);
        var (least, most, i) = (uint.MaxValue, 0u, 0);
        if (all.Length >= Vector<uint>.Count)
        {
            var (low, high) = (new Vector<uint>(uint.MaxValue), Vector<uint>.Zero);
            for (; i <= all.Length - Vector<uint>.Count; i += Vector<uint>.Count)
            {
                var some = new Vector<uint>(all[i..]) ^ new Vector<uint>(flip);
                (low, high) = (Vector.Min(low, some), Vector.Max(high, some));
            }

            for (var j = 0; j < Vector<uint>.Count; j++) (least, most) = (Math.Min(least, low[j]), Math.Max(most, high[j]));
        }

        for (; i < all.Length; i++) (least, most) = (Math.Min(least, (all[i] ^ flip)), Math.Max(most, (all[i] ^ flip)));
        return (least, most);
    }

    /// <summary>One of the words that rows are sorted by: a column of 32 bits, or half of one of 64, with some bits turned around.</summary>
    public readonly struct Word(Array column, int half, uint turn)
    {
        readonly int[]? narrow = column as int[];
        readonly long[]? wide = column as long[];

        /// <summary>The words of some rows of a wide column, each in a number of 64 bits.</summary>
        Vector<long> Of(Vector<long> all) => (half == 1 ? all & new Vector<long>(uint.MaxValue) : Vector.ShiftRightLogical(all, 32)) ^ new Vector<long>(turn);

        uint Of(long one) => (uint)(half == 1 ? one : one >> 32) ^ turn;

        public (uint Least, uint Most) RangeOf(int from, int to)
        {
            if (wide is null) return Sorting.RangeOf(narrow.AsSpan(from, to - from), turn);
            ReadOnlySpan<long> all = wide.AsSpan(from, to - from);
            var (least, most, i) = (uint.MaxValue, 0u, 0);
            if (all.Length >= Vector<long>.Count)
            {
                var (low, high) = (new Vector<long>(uint.MaxValue), Vector<long>.Zero);
                for (; i <= all.Length - Vector<long>.Count; i += Vector<long>.Count)
                {
                    var some = Of(new Vector<long>(all[i..]));
                    (low, high) = (Vector.Min(low, some), Vector.Max(high, some));
                }

                for (var j = 0; j < Vector<long>.Count; j++) (least, most) = (Math.Min(least, (uint)low[j]), Math.Max(most, (uint)high[j]));
            }

            for (; i < all.Length; i++) (least, most) = (Math.Min(least, Of(all[i])), Math.Max(most, Of(all[i])));
            return (least, most);
        }

        /// <summary>Makes room at the end of the keys of some rows, and puts how far the word of each is above the least of all there.</summary>
        public void Append(Span<ulong> keys, int from, uint least, int bits)
        {
            if (wide is null)
            {
                Sorting.Append(keys, narrow.AsSpan(from), turn, least, bits);
                return;
            }

            ReadOnlySpan<long> all = wide.AsSpan(from);
            var i = 0;
            for (; i <= keys.Length - Vector<long>.Count; i += Vector<long>.Count)
                (Vector.ShiftLeft(new Vector<ulong>(keys[i..]), bits) | Vector.AsVectorUInt64(Of(new Vector<long>(all[i..])) - new Vector<long>(least))).CopyTo(keys[i..]);
            for (; i < keys.Length; i++) keys[i] = keys[i] << bits | (Of(all[i]) - least);
        }

        /// <summary>The same for rows in an order.</summary>
        public void Append(Span<ulong> keys, ReadOnlySpan<int> order, uint least, int bits)
        {
            if (wide is null)
                for (var i = 0; i < keys.Length; i++) keys[i] = keys[i] << bits | (((uint)narrow![order[i]] ^ turn) - least);
            else
                for (var i = 0; i < keys.Length; i++) keys[i] = keys[i] << bits | (Of(wide[order[i]]) - least);
        }
    }

    static void Append(Span<ulong> keys, ReadOnlySpan<int> words, uint turn, uint least, int bits)
    {
        var i = 0;
        for (; i <= keys.Length - Vector<uint>.Count; i += Vector<uint>.Count)
        {
            Vector.Widen((Vector.AsVectorUInt32(new Vector<int>(words[i..])) ^ new Vector<uint>(turn)) - new Vector<uint>(least), out var first, out var second);
            var one = keys[i..];
            var two = one[Vector<ulong>.Count..];
            (Vector.ShiftLeft(new Vector<ulong>(one), bits) | first).CopyTo(one);
            (Vector.ShiftLeft(new Vector<ulong>(two), bits) | second).CopyTo(two);
        }

        for (; i < keys.Length; i++) keys[i] = keys[i] << bits | (((uint)words[i] ^ turn) - least);
    }

    /// <summary>Makes room at the end of keys, and puts the place of each there. That of the first is given, and how many bits of the keys go for it.</summary>
    public static void AppendPlaces(Span<ulong> keys, int first, int cut, int bits)
    {
        var i = 0;
        var places = Vector.CreateSequence((ulong)first, 1ul);
        for (; i <= keys.Length - Vector<ulong>.Count; i += Vector<ulong>.Count)
        {
            (Vector.ShiftLeft(Vector.ShiftRightLogical(new Vector<ulong>(keys[i..]), cut), bits) | places).CopyTo(keys[i..]);
            places += new Vector<ulong>((ulong)Vector<ulong>.Count);
        }

        for (; i < keys.Length; i++) keys[i] = keys[i] >> cut << bits | (uint)(first + i);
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

    /// <summary>Whether no word, taken as unsigned, is smaller than the one before it.</summary>
    public static bool IsRisingOrEqual(ReadOnlySpan<int> words, uint flip = 0)
    {
        var all = MemoryMarshal.Cast<int, uint>(words);
        var flips = new Vector<uint>(flip);
        var i = 1;
        for (; i <= all.Length - Vector<uint>.Count; i += Vector<uint>.Count)
            if (Vector.GreaterThanAny(new Vector<uint>(all[(i - 1)..]) ^ flips, new Vector<uint>(all[i..]) ^ flips))
                return false;
        for (; i < all.Length; i++)
            if ((all[i - 1] ^ flip) > (all[i] ^ flip))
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

    /// <summary>Counts every digit of some keys, a few keys at a time so that they are read from memory once.</summary>
    /// <param name="shifts">Where each digit begins, and where the last one ends.</param>
    /// <param name="places">The counts of all digits, each as long as the longest needs.</param>
    public static void Count(ReadOnlySpan<long> keys, ReadOnlySpan<int> shifts, Span<int> places)
    {
        const int Some = 1 << 10;
        var most = places.Length / (shifts.Length - 1);
        fixed (long* key = keys)
        fixed (int* place = places)
            for (var from = 0; from < keys.Length; from += Some)
                for (var digit = 0; digit + 1 < shifts.Length; digit++)
                {
                    var (shift, mask, to) = (shifts[digit], (1ul << (shifts[digit + 1] - shifts[digit])) - 1, Math.Min(from + Some, keys.Length));
                    var own = place + digit * most;
                    for (var i = from; i < to; i++) own[(ulong)key[i] >> shift & mask]++;
                }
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

    static void Move(long* keys, int rows, int shift, Span<int> places, long* target)
    {
        var mask = (ulong)places.Length - 1;
        fixed (int* place = places)
            for (var i = 0; i < rows; i++) target[place[(ulong)keys[i] >> shift & mask]++] = keys[i];
    }

    /// <summary>
    /// The same for keys that go to memory. A line of 64 bytes is collected for each place and written at once, past the caches. Otherwise
    /// memory would send every line first, only to have all of it replaced. A line is written when the next one begins, because a core that
    /// reads a whole line right after it wrote the last part of it waits for that.
    /// </summary>
    public static void MoveFar(long[] keys, int from, int to, int shift, Span<int> places, long[] target)
    {
        const int Line = 8;
        var mask = (ulong)places.Length - 1;
        var lines = (long*)NativeMemory.AlignedAlloc((nuint)(places.Length * Line * sizeof(long)), Line * sizeof(long));
        var firsts = places.ToArray();
        fixed (long* key = keys, result = target)
        fixed (int* place = places, first = firsts)
        {
            // Places are counted from the last beginning of a line in memory before the target.
            var before = (int)((nuint)result / sizeof(long) % Line);
            var origin = result - before;
            for (var digit = 0; digit < places.Length; digit++) first[digit] = place[digit] += before;
            for (var i = from; i < to; i++)
            {
                var digit = (ulong)key[i] >> shift & mask;
                var at = place[digit]++;
                var line = lines + Line * digit;
                if ((at & (Line - 1)) == 0) Write(line, origin, first[digit], at);
                line[at & (Line - 1)] = key[i];
            }

            for (var digit = 0; digit < places.Length; digit++)
            {
                var end = place[digit];
                for (var j = Math.Max(first[digit], (end - 1) & -Line); j < end; j++) origin[j] = lines[Line * digit + (j & (Line - 1))];
            }
        }

        NativeMemory.AlignedFree(lines);
        Thread.MemoryBarrier();

        // Another core may have the rest of the first line and of the last.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Write(long* line, long* origin, int first, int end)
        {
            var begin = end - Line;
            if (begin < first)
            {
                for (var j = first; j < end; j++) origin[j] = line[j & (Line - 1)];
            }
            else if (Vector512.IsHardwareAccelerated)
            {
                Vector512.StoreAlignedNonTemporal(Vector512.LoadAligned(line), origin + begin);
            }
            else
            {
                Vector256.StoreAlignedNonTemporal(Vector256.LoadAligned(line), origin + begin);
                Vector256.StoreAlignedNonTemporal(Vector256.LoadAligned(line + Line / 2), origin + begin + Line / 2);
            }
        }
    }

    /// <summary>Sorts a few keys by some of their bits on one core. Whatever is below these must be in order already.</summary>
    /// <param name="shifts">Where each digit begins, and where the last one ends.</param>
    /// <param name="places">As many entries as all digits need, each as many as the longest.</param>
    /// <param name="fewRows">Below how many the keys are compared.</param>
    /// <param name="other">Room for as many keys, where they are afterwards if the number of digits is odd.</param>
    public static void SortNear(Span<long> keys, Span<long> other, ReadOnlySpan<int> shifts, Span<int> places, int fewRows)
    {
        var digits = shifts.Length - 1;
        if (keys.Length < fewRows)
        {
            MemoryMarshal.Cast<long, ulong>(keys).Sort();
            if (digits % 2 != 0) keys.CopyTo(other);
            return;
        }

        places.Clear();
        fixed (long* key = keys, target = other)
        {
            Count(keys, shifts, places);
            long* source = key, result = target;
            for (var digit = 0; digit < digits; digit++)
            {
                var own = places.Slice(digit * (places.Length / digits), 1 << (shifts[digit + 1] - shifts[digit]));
                Accumulate(own);
                Move(source, keys.Length, shifts[digit], own, result);
                var moved = source;
                source = result;
                result = moved;
            }
        }
    }

    /// <summary>Turns how many keys have each digit into where the first of them goes.</summary>
    public static int Accumulate(Span<int> places)
    {
        var total = 0;
        foreach (ref var place in places) (place, total) = (total, total + place);
        return total;
    }

    /// <summary>Divides bits into digits that are about as long as each other.</summary>
    public static int[] Shifts(int from, int size, int most)
    {
        var shifts = new int[(size + most - 1) / most + 1];
        for (var digit = 0; digit < shifts.Length; digit++) shifts[digit] = from + size * digit / (shifts.Length - 1);
        return shifts;
    }

    /// <summary>The first of some keys that is equal to the one before it in what is left of them after a shift, or -1.</summary>
    public static int NextEqual(ReadOnlySpan<ulong> keys, int from, int to, int shift)
    {
        var i = from;
        for (; i <= to - Vector<ulong>.Count; i += Vector<ulong>.Count)
            if (Vector.EqualsAny(Vector.ShiftRightLogical(new Vector<ulong>(keys[(i - 1)..]) ^ new Vector<ulong>(keys[i..]), shift), Vector<ulong>.Zero))
                break;
        for (; i < to; i++)
            if ((keys[i - 1] ^ keys[i]) >> shift == 0)
                return i;
        return -1;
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
