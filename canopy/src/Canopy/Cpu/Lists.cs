using System.Numerics;

namespace Canopy.Cpu;

/// <summary>Rows that are put into lists. Each says which list it belongs in, and what is kept of it there.</summary>
interface IListed
{
    /// <summary>How many numbers are kept of each row.</summary>
    int Size { get; }

    /// <summary>How many numbers say all about a row that is on its way: what is kept of it, and whatever else its list depends on.</summary>
    int Carried { get; }

    /// <summary>The list of a row, or a number that no list has if it is left out.</summary>
    int ListOf(int row);

    /// <summary>The same for a row that is on its way.</summary>
    int ListOf(int[] carried, int at);

    /// <summary>Writes what is kept of a row.</summary>
    void Keep(int row, int[] to, int at);

    /// <summary>The same for one that is on its way.</summary>
    void Keep(int[] carried, int from, int[] to, int at);

    /// <summary>Sends a row on its way.</summary>
    void Carry(int row, int[] to, int at);
}

/// <summary>Rows whose lists a column says.</summary>
/// <param name="values">What is kept of each row, or null for its number.</param>
readonly struct ByColumn(int[] lists, int[]? values) : IListed
{
    public int Size => 1;

    public int Carried => 2;

    public int ListOf(int row) => lists[row];

    public int ListOf(int[] carried, int at) => carried[at + 1];

    public void Keep(int row, int[] to, int at) => to[at] = values is null ? row : values[row];

    public void Keep(int[] carried, int from, int[] to, int at) => to[at] = carried[from];

    public void Carry(int row, int[] to, int at)
    {
        to[at + 1] = lists[row];
        to[at] = values is null ? row : values[row];
    }
}

/// <summary>Rows that are found by one number, where each number has a list of its own.</summary>
/// <param name="left">Below zero for each row that is left out, or null if none is.</param>
readonly struct ByNumber(KeyIndex index, int[]? left, int[] words, int[]? values = null) : IListed
{
    public int Size => 1;

    public int Carried => 2;

    public int ListOf(int row) => left is null || left[row] >= 0 ? index.Place(words[row]) : -1;

    public int ListOf(int[] carried, int at) => carried[at + 1];

    public void Keep(int row, int[] to, int at) => to[at] = values is null ? row : values[row];

    public void Keep(int[] carried, int from, int[] to, int at) => to[at] = carried[from];

    public void Carry(int row, int[] to, int at)
    {
        to[at + 1] = index.Place(words[row]);
        to[at] = values is null ? row : values[row];
    }
}

/// <summary>The same for two numbers.</summary>
readonly struct ByNumbers(KeyIndex index, int[]? left, int[] first, int[] second, int[]? values = null) : IListed
{
    public int Size => 1;

    public int Carried => 2;

    public int ListOf(int row) => left is null || left[row] >= 0 ? index.Place(first[row], second[row]) : -1;

    public int ListOf(int[] carried, int at) => carried[at + 1];

    public void Keep(int row, int[] to, int at) => to[at] = values is null ? row : values[row];

    public void Keep(int[] carried, int from, int[] to, int at) => to[at] = carried[from];

    public void Carry(int row, int[] to, int at)
    {
        to[at + 1] = index.Place(first[row], second[row]);
        to[at] = values is null ? row : values[row];
    }
}

/// <summary>Rows that are found by the hash of one word, which is kept before the row.</summary>
readonly struct ByWord(KeyIndex index, int[]? left, int[] words, int[]? values = null) : IListed
{
    public int Size => 2;

    public int Carried => 2;

    public int ListOf(int row) => left is null || left[row] >= 0 ? index.Place(words[row]) : -1;

    public int ListOf(int[] carried, int at) => index.Place(carried[at]);

    public void Keep(int row, int[] to, int at)
    {
        to[at + 1] = values is null ? row : values[row];
        to[at] = words[row];
    }

    public void Keep(int[] carried, int from, int[] to, int at)
    {
        to[at + 1] = carried[from + 1];
        to[at] = carried[from];
    }

    public void Carry(int row, int[] to, int at) => Keep(row, to, at);
}

/// <summary>The same for two words.</summary>
readonly struct ByTwoWords(KeyIndex index, int[]? left, int[] first, int[] second, int[]? values = null) : IListed
{
    public int Size => 3;

    public int Carried => 3;

    public int ListOf(int row) => left is null || left[row] >= 0 ? index.Place(first[row], second[row]) : -1;

    public int ListOf(int[] carried, int at) => index.Place(carried[at], carried[at + 1]);

    public void Keep(int row, int[] to, int at)
    {
        to[at + 2] = values is null ? row : values[row];
        to[at + 1] = second[row];
        to[at] = first[row];
    }

    public void Keep(int[] carried, int from, int[] to, int at)
    {
        to[at + 2] = carried[from + 2];
        to[at + 1] = carried[from + 1];
        to[at] = carried[from];
    }

    public void Carry(int row, int[] to, int at) => Keep(row, to, at);
}

/// <summary>The same for any number of words.</summary>
readonly struct ByWords(KeyIndex index, int[]? left, int[][] words, int[]? values = null) : IListed
{
    public int Size { get; } = KeyIndex.IntsFor(words.Length);

    public int Carried => Size;

    public int ListOf(int row)
    {
        if (left is not null && left[row] < 0) return -1;
        var hash = 0u;
        foreach (var word in words) hash = CpuColumns.Hash(hash, word[row]);
        return index.PlaceOf(hash);
    }

    public int ListOf(int[] carried, int at) => index.Place(carried.AsSpan(at, words.Length));

    public void Keep(int row, int[] to, int at)
    {
        for (var i = 0; i < words.Length; i++) to[at + i] = words[i][row];
        to[at + Size - 1] = values is null ? row : values[row];
    }

    public void Keep(int[] carried, int from, int[] to, int at) => carried.AsSpan(from, Size).CopyTo(to.AsSpan(at));

    public void Carry(int row, int[] to, int at) => Keep(row, to, at);
}

/// <summary>Puts the rows of each list together, in order.</summary>
static class Lists
{
    /// <param name="places">How many lists there are.</param>
    /// <param name="starts">Gets where the rows of each list begin, and after the last list where they end.</param>
    /// <param name="makeMembers">Makes the array for so many rows.</param>
    public static int[] Make<T>(T listed, int rows, int places, int[] starts, Func<int, int[]> makeMembers, Workers workers, Arrays arrays) where T : struct, IListed
    {
        var parts = Math.Min(workers.PartsOf(rows), workers.Count);
        if ((parts > 1 && (long)places * parts > rows) || IsFar(places, (long)listed.Size * rows)) return MakeInRanges(listed, rows, places, starts, makeMembers, workers, arrays);
        if (parts > 1)
        {
            var own = Count(new Rows<T>(listed), rows, places, parts, workers, arrays);
            starts[places] = Accumulate(own, places, 0, starts);
            var found = makeMembers(starts[places]);
            Place(new Rows<T>(listed), own, rows, places, found, workers, arrays);
            return found;
        }

        Array.Clear(starts, 0, places + 1);
        for (var i = 0; i < rows; i++)
            if (listed.ListOf(i) is var list && (uint)list < (uint)places)
                starts[list]++;
        var total = 0;
        for (var i = 0; i <= places; i++) (starts[i], total) = (total, total + starts[i]);
        var members = makeMembers(starts[places]);
        for (var i = 0; i < rows; i++)
            if (listed.ListOf(i) is var list && (uint)list < (uint)places)
                listed.Keep(i, members, listed.Size * starts[list]++);

        // Every start moved on to where the next list begins.
        for (var i = places; i > 0; i--) starts[i] = starts[i - 1];
        starts[0] = 0;
        return members;
    }

    /// <summary>The same for rows whose lists a column says, which are in order already more often than not.</summary>
    /// <param name="values">What is kept of each row, or null for its number.</param>
    public static int[] Make(int[] keys, int[]? values, int rows, int places, int[] starts, Func<int, int[]> makeMembers, Workers workers, Arrays arrays) =>
        MakeSorted(keys, values, rows, places, starts, makeMembers, workers) ?? Make(new ByColumn(keys, values), rows, places, starts, makeMembers, workers, arrays);

    /// <summary>
    /// The same for rows that are in the order of their lists already, as the rows of many tables are: their lists are the rows one after another, so
    /// only where each begins has to be found. Null if they are not in order, or some are in a list before the first. One look through the rows says so,
    /// which stops at the first that is out of order.
    /// </summary>
    public static int[]? MakeSorted(int[] keys, int[]? values, int rows, int places, int[] starts, Func<int, int[]> makeMembers, Workers workers)
    {
        if ((rows > 0 && keys[0] < 0) || !IsInOrder(keys, rows, workers)) return null;

        // Lists that there are not are after all others.
        var found = After(keys, 0, rows, places - 1);
        workers.For(found, (_, from, to) =>
        {
            // Each core says where the lists begin that come after that of the row before its own. The first row of a list writes last, and a list without
            // rows begins where the next one does. No row is asked anything, as whether a list ends with it is as good as chance.
            if (from == to) return;
            var (before, last) = (from == 0 ? -1 : keys[from - 1], keys[to - 1]);
            Array.Fill(starts, int.MaxValue, before + 1, last - before);
            for (var i = to - 1; i >= 0 && i >= from && keys[i] > before; i--) starts[keys[i]] = i;
            var next = int.MaxValue;
            for (var list = last; list > before; list--) starts[list] = next = Math.Min(next, starts[list]);
        });
        var behind = found == 0 ? 0 : keys[found - 1] + 1;
        Array.Fill(starts, found, behind, places + 1 - behind);
        var members = makeMembers(found);
        workers.For(found, (_, from, to) =>
        {
            if (values is not null)
            {
                Array.Copy(values, from, members, from, to - from);
                return;
            }

            for (; from <= to - Vector<int>.Count; from += Vector<int>.Count) Vector.CreateSequence(from, 1).CopyTo(members, from);
            for (; from < to; from++) members[from] = from;
        });
        return members;
    }

    /// <summary>Whether no row has a smaller key than the one before it.</summary>
    static bool IsInOrder(int[] keys, int rows, Workers workers)
    {
        const int Block = 4096;
        var isMixed = false;
        workers.For(rows, (_, from, to) =>
        {
            for (var i = Math.Max(from, 1); i < to && !Volatile.Read(ref isMixed);)
            {
                var (end, falls) = (Math.Min(i + Block, to), false);
                for (; !falls && i <= end - Vector<int>.Count; i += Vector<int>.Count) falls = Vector.GreaterThanAny(new Vector<int>(keys, i - 1), new Vector<int>(keys, i));
                for (; !falls && i < end; i++) falls = keys[i - 1] > keys[i];
                if (falls) Volatile.Write(ref isMixed, true);
            }
        });
        return !isMixed;
    }

    /// <summary>The first of some rows in order whose key is larger than this one, or where they end.</summary>
    static int After(int[] keys, int from, int to, int key)
    {
        while (from < to)
        {
            var middle = from + (to - from) / 2;
            if (keys[middle] > key) to = middle;
            else from = middle + 1;
        }

        return from;
    }

    /// <summary>
    /// Whether the starts and the members are more than the last cache holds, so that even one core is faster if it first brings the rows
    /// together whose lists are near each other.
    /// </summary>
    static bool IsFar(int places, long members) => sizeof(int) * (places + members) > Sorting.LastCache;

    /// <summary>Some rows, counted from the first of them.</summary>
    interface ISome
    {
        int ListOf(int i);

        void Keep(int i, int[] to, int at);

        int Size { get; }
    }

    readonly struct Rows<T>(T listed) : ISome where T : struct, IListed
    {
        public int Size => listed.Size;

        public int ListOf(int i) => listed.ListOf(i);

        public void Keep(int i, int[] to, int at) => listed.Keep(i, to, at);
    }

    /// <summary>Rows on their way, from one of them and one list on.</summary>
    readonly struct Way<T>(T listed, int[] carried, int from, int firstList) : ISome where T : struct, IListed
    {
        public int Size => listed.Size;

        public int ListOf(int i) => listed.ListOf(carried, listed.Carried * (from + i)) - firstList;

        public void Keep(int i, int[] to, int at) => listed.Keep(carried, listed.Carried * (from + i), to, at);
    }

    // Each part of the rows counts its own rows of each list, so cores never wait for each other.

    static int[][] Count<T>(T some, int rows, int places, int parts, Workers workers, Arrays arrays) where T : struct, ISome
    {
        var own = new int[parts][];
        workers.Each(parts, part =>
        {
            var count = own[part] = arrays.Rent<int>(places);
            Array.Clear(count, 0, places);
            for (var (i, end) = (From(rows, part, parts), From(rows, part + 1, parts)); i < end; i++)
                if (some.ListOf(i) is var list && (uint)list < (uint)places)
                    count[list]++;
        });
        return own;
    }

    static int From(int rows, int part, int parts) => (int)((long)rows * part / parts);

    /// <summary>Turns the counts into the place of the first row of each, and returns the place after all.</summary>
    static int Accumulate(int[][] own, int places, int total, Span<int> starts)
    {
        for (var i = 0; i < places; i++)
        {
            starts[i] = total;
            foreach (var count in own) (count[i], total) = (total, total + count[i]);
        }

        return total;
    }

    static void Place<T>(T some, int[][] own, int rows, int places, int[] members, Workers workers, Arrays arrays) where T : struct, ISome => workers.Each(own.Length, part =>
    {
        var next = own[part];
        for (var (i, end) = (From(rows, part, own.Length), From(rows, part + 1, own.Length)); i < end; i++)
            if (some.ListOf(i) is var list && (uint)list < (uint)places)
                some.Keep(i, members, some.Size * next[list]++);
        arrays.Return(next);
    });

    /// <summary>
    /// First puts the rows whose lists are near each other together, and then each core has some of these ranges to itself. So all that a
    /// core works with at a time is near. A range that has far more rows than others, because many are in one list, is divided among cores.
    /// </summary>
    static int[] MakeInRanges<T>(T listed, int rows, int places, int[] starts, Func<int, int[]> makeMembers, Workers workers, Arrays arrays) where T : struct, IListed
    {
        const int Most = 256;
        var shift = 0;
        while (places - 1 >> shift >= Most) shift++;
        var ranges = (places - 1 >> shift) + 1;
        var parts = workers.PartsOf(rows);
        var next = new int[parts][];
        workers.For(rows, (part, from, to) =>
        {
            var count = next[part] = new int[ranges];
            for (var i = from; i < to; i++)
                if (listed.ListOf(i) is var list && (uint)list < (uint)places)
                    count[list >> shift]++;
        });
        var firsts = new int[ranges + 1];
        firsts[ranges] = Accumulate(next, ranges, 0, firsts);
        var total = firsts[ranges];
        var carried = arrays.Rent<int>(checked(listed.Carried * total));
        workers.For(rows, (part, from, to) =>
        {
            var at = next[part];
            for (var i = from; i < to; i++)
                if (listed.ListOf(i) is var list && (uint)list < (uint)places)
                    listed.Carry(i, carried, listed.Carried * at[list >> shift]++);
        });
        var members = makeMembers(total);
        starts[places] = total;
        var many = workers.Count == 1 ? total : 2 * (total / workers.Count) + workers.Grain;
        workers.Each(ranges, range =>
        {
            var (from, count) = (firsts[range], firsts[range + 1] - firsts[range]);
            if (count > many) return;
            var (first, end) = (range << shift, (int)Math.Min((long)(range + 1) << shift, places));
            var some = new Way<T>(listed, carried, from, first);
            var own = starts.AsSpan(first, end - first);
            own.Clear();
            for (var i = 0; i < count; i++) own[some.ListOf(i)]++;
            var place = from;
            for (var i = 0; i < own.Length; i++) (own[i], place) = (place, place + own[i]);
            for (var i = 0; i < count; i++) some.Keep(i, members, some.Size * own[some.ListOf(i)]++);
            for (var i = own.Length - 1; i > 0; i--) own[i] = own[i - 1];
            if (own.Length > 0) own[0] = from;
        });
        for (var range = 0; range < ranges; range++)
        {
            var (from, count) = (firsts[range], firsts[range + 1] - firsts[range]);
            if (count <= many) continue;
            var (first, end) = (range << shift, (int)Math.Min((long)(range + 1) << shift, places));
            var some = new Way<T>(listed, carried, from, first);
            var own = Count(some, count, end - first, workers.Count, workers, arrays);
            Accumulate(own, end - first, from, starts.AsSpan(first));
            Place(some, own, count, end - first, members, workers, arrays);
        }

        arrays.Return(carried);
        return members;
    }
}

/// <summary>Puts the rows of each list in the order of the words of their keys, and those of equal keys in the order of one word more.</summary>
static class Arranging
{
    /// <param name="starts">Where the rows of each list begin, and after the last list where they end.</param>
    /// <param name="members">The rows, so many numbers for each, of which the first are the words of its key and the last is the row.</param>
    /// <param name="words">How many words of the key are kept with each row, which may be none.</param>
    /// <param name="order">What the rows are put in order by, one word for each row.</param>
    /// <param name="values">Gets that word for each row, in the order of the members.</param>
    public static void Arrange(int[] starts, int places, int[] members, int stride, int words, int[] order, int[] values, Workers workers)
    {
        // Cores share the work by the rows, not by the places: a few places may have very many rows each.
        var total = starts[places];
        var parts = workers.PartsOf(total);
        workers.Each(parts, part =>
        {
            var (begin, end) = (PlaceFrom(Workers.FirstOf(part, parts, total)), part + 1 == parts ? places : PlaceFrom(Workers.FirstOf(part + 1, parts, total)));
            var (firsts, at, held) = (Array.Empty<ulong>(), Array.Empty<int>(), Array.Empty<int>());
            for (var place = begin; place < end; place++)
            {
                var (from, to) = (starts[place], starts[place + 1]);
                var count = to - from;
                var isInOrder = true;
                for (var t = from; t < to; t++)
                {
                    values[t] = order[members[t * stride + stride - 1]];
                    if (t > from && isInOrder) isInOrder = Compare(t - 1, t) <= 0;
                }

                if (isInOrder) continue;

                // Most lists are short, and a short one is put in order soonest by moving each row to its place among those before it.
                if (words == 0 && stride == 1 && count <= 32)
                {
                    for (var i = from + 1; i < to; i++)
                    {
                        var (row, value) = (members[i], values[i]);
                        var j = i;
                        for (; j > from && (uint)values[j - 1] > (uint)value; j--) (members[j], values[j]) = (members[j - 1], values[j - 1]);
                        (members[j], values[j]) = (row, value);
                    }

                    continue;
                }

                if (at.Length < count)
                {
                    var room = (int)BitOperations.RoundUpToPowerOf2((uint)count);
                    (firsts, at, held) = (new ulong[room], new int[room], new int[room * (stride + 1)]);
                }

                members.AsSpan(from * stride, count * stride).CopyTo(held);
                values.AsSpan(from, count).CopyTo(held.AsSpan(count * stride));
                for (var i = 0; i < count; i++)
                {
                    at[i] = i;
                    firsts[i] = words == 0 ? (uint)values[from + i] : (ulong)(uint)members[(from + i) * stride] << 32 | (words == 1 ? (uint)values[from + i] : (uint)members[(from + i) * stride + 1]);
                }

                if (words <= 1) firsts.AsSpan(0, count).Sort(at.AsSpan(0, count));
                else at.AsSpan(0, count).Sort((one, other) => CompareHeld(one, other, count));
                for (var i = 0; i < count; i++)
                {
                    held.AsSpan(at[i] * stride, stride).CopyTo(members.AsSpan((from + i) * stride));
                    values[from + i] = held[count * stride + at[i]];
                }
            }

            int Compare(int one, int other)
            {
                for (var i = 0; i < words; i++)
                    if (members[one * stride + i] != members[other * stride + i])
                        return ((uint)members[one * stride + i]).CompareTo((uint)members[other * stride + i]);
                return ((uint)values[one]).CompareTo((uint)values[other]);
            }

            int CompareHeld(int one, int other, int count)
            {
                for (var i = 0; i < words; i++)
                    if (held[one * stride + i] != held[other * stride + i])
                        return ((uint)held[one * stride + i]).CompareTo((uint)held[other * stride + i]);
                return ((uint)held[count * stride + one]).CompareTo((uint)held[count * stride + other]);
            }
        });

        // The first place whose rows begin there or later.
        int PlaceFrom(int row)
        {
            var (low, high) = (0, places);
            while (low < high)
            {
                var middle = (low + high) >>> 1;
                if (starts[middle] < row) low = middle + 1;
                else high = middle;
            }

            return low;
        }
    }
}
