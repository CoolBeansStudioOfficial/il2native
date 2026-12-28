using System.Numerics;

namespace Canopy.Cpu;

/// <summary>
/// Gives each row the number of its group without sorting the rows: groups are numbered in the order of their words, as a sort would
/// leave them, and only they are sorted. Keys whose values need few bits are places of an array themselves. Otherwise each core finds its
/// own groups in a hash table, and these are put together at the end (Xue and Marcus, arXiv 2505.04153, for thread-local tables where
/// groups are few).
/// </summary>
static class Hashing
{
    /// <summary>From how many rows on it is tried.</summary>

    /// <summary>The most bits of a key that is a place itself.</summary>
    const int DirectBits = 20;

    /// <summary>How many rows are looked at to guess how many groups there are.</summary>
    const int Sample = 2048;

    /// <summary>
    /// Writes the number of each row's group into <paramref name="ids"/> and gives the first row of each group, or null if sorting is
    /// faster: rows that are in order already, keys of more than 64 bits, or nearly as many groups as rows.
    /// </summary>
    public static int[]? Group(int[][] words, int[] turns, int rows, int[] ids, Workers workers)
    {
        if (rows < workers.Bounds.GroupByTableRows || IsInOrder(words, turns, rows)) return null;
        var parts = workers.Count;
        var (least, bits) = (new uint[words.Length], new int[words.Length]);
        var total = 0;
        for (var w = 0; w < words.Length; w++)
        {
            var ranges = new (uint Least, uint Most)[parts];
            var (word, turn) = (words[w], (uint)turns[w]);
            workers.Each(parts, p => ranges[p] = Sorting.RangeOf(word.AsSpan(Workers.FirstOf(p, parts, rows), Workers.FirstOf(p + 1, parts, rows) - Workers.FirstOf(p, parts, rows)), turn));
            (least[w], var most) = (ranges.Min(r => r.Least), ranges.Max(r => r.Most));
            bits[w] = 32 - BitOperations.LeadingZeroCount(most - least[w]);
            total += bits[w];
        }

        if (total > 64) return null;
        return total <= DirectBits && 1 << total <= Math.Max(rows / 8, 256) ? Direct(words, turns, least, bits, total, rows, ids, workers) : Table(words, turns, least, bits, total, rows, ids, workers);
    }

    static bool IsInOrder(int[][] words, int[] turns, int rows)
    {
        if (words is [var only]) return Sorting.IsRisingOrEqual(only.AsSpan(0, rows), (uint)turns[0]);
        for (var i = 1; i < rows; i++)
        {
            var w = 0;
            while (w < words.Length && words[w][i] == words[w][i - 1]) w++;
            if (w < words.Length && (uint)(words[w][i] ^ turns[w]) < (uint)(words[w][i - 1] ^ turns[w])) return false;
        }

        return true;
    }

    static ulong Key(int[][] words, int[] turns, uint[] least, int[] bits, int row)
    {
        var key = 0UL;
        for (var w = 0; w < words.Length; w++) key = key << bits[w] | ((uint)(words[w][row] ^ turns[w]) - least[w]);
        return key;
    }

    /// <summary>Keys are places of an array, so groups are in order without a sort.</summary>
    static int[] Direct(int[][] words, int[] turns, uint[] least, int[] bits, int total, int rows, int[] ids, Workers workers)
    {
        var size = 1 << total;
        var parts = Math.Max(1, Math.Min(workers.Count, rows / (4 * size)));
        var found = new int[parts][];
        workers.Each(parts, p =>
        {
            var (from, to) = (Workers.FirstOf(p, parts, rows), Workers.FirstOf(p + 1, parts, rows));
            var first = new int[size];
            Array.Fill(first, -1);
            if (words is [var only])
            {
                var (low, turn) = (least[0], turns[0]);
                for (var i = from; i < to; i++)
                {
                    var key = (int)((uint)(only[i] ^ turn) - low);
                    ids[i] = key;
                    if (first[key] < 0) first[key] = i;
                }
            }
            else
            {
                for (var i = from; i < to; i++)
                {
                    var key = (int)Key(words, turns, least, bits, i);
                    ids[i] = key;
                    if (first[key] < 0) first[key] = i;
                }
            }

            found[p] = first;
        });

        // Parts hold rows one after another, so the first part that has a key has its first row.
        var rank = found[0];
        var firsts = new List<int>();
        for (var key = 0; key < size; key++)
        {
            var row = rank[key];
            for (var p = 1; row < 0 && p < parts; p++) row = found[p][key];
            if (row < 0) continue;
            rank[key] = firsts.Count;
            firsts.Add(row);
        }

        workers.For(rows, (_, from, to) =>
        {
            for (var i = from; i < to; i++) ids[i] = rank[ids[i]];
        });
        return [.. firsts];
    }

    /// <summary>
    /// How many groups there may be, by how many of a few rows are seen once and twice (Chao, 1984). All of them may be different, and
    /// then this says so.
    /// </summary>
    static long Estimate(int[][] words, int[] turns, uint[] least, int[] bits, int rows)
    {
        var sampled = Math.Min(Sample, rows);
        var seen = new Dictionary<ulong, int>(sampled * 2);
        var step = rows / sampled;
        for (var i = 0; i < sampled; i++)
        {
            // Not always the same place of a step, or rows that come again after so many would look alike.
            var key = Key(words, turns, least, bits, i * step + i * 7 % step);
            seen[key] = seen.GetValueOrDefault(key) + 1;
        }

        var (once, twice) = (0L, 0L);
        foreach (var times in seen.Values)
        {
            if (times == 1) once++;
            else if (times == 2) twice++;
        }

        return seen.Count + once * once / (2 * twice + 1);
    }

    /// <summary>Keys and the numbers of their groups, in a table that is never more than half full.</summary>
    struct Keys
    {
        ulong[] keys;
        int[] numbers;
        int shift;
        public List<ulong> All;
        public List<int> Firsts;

        public Keys(int expected)
        {
            var places = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(expected * 2, 16));
            (keys, numbers, shift) = (new ulong[places], new int[places], 64 - BitOperations.Log2((uint)places));
            Array.Fill(numbers, -1);
            (All, Firsts) = (new(expected), new(expected));
        }

        /// <summary>The number of a key's group, which is a new one if it was not there.</summary>
        public int Of(ulong key, int row)
        {
            var mask = keys.Length - 1;
            for (var at = (int)(key * 0x9E3779B97F4A7C15 >> shift); ; at = at + 1 & mask)
            {
                var number = numbers[at];
                if (number < 0) return Add(at, key, row);
                if (keys[at] == key) return number;
            }
        }

        int Add(int at, ulong key, int row)
        {
            var number = All.Count;
            (keys[at], numbers[at]) = (key, number);
            All.Add(key);
            Firsts.Add(row);
            if (All.Count * 2 > keys.Length) Grow();
            return number;
        }

        void Grow()
        {
            (keys, numbers, shift) = (new ulong[keys.Length * 2], new int[keys.Length * 2], shift - 1);
            Array.Fill(numbers, -1);
            var mask = keys.Length - 1;
            for (var number = 0; number < All.Count; number++)
            {
                var at = (int)(All[number] * 0x9E3779B97F4A7C15 >> shift);
                while (numbers[at] >= 0) at = at + 1 & mask;
                (keys[at], numbers[at]) = (All[number], number);
            }
        }
    }

    static int[]? Table(int[][] words, int[] turns, uint[] least, int[] bits, int total, int rows, int[] ids, Workers workers)
    {
        var guess = Estimate(words, turns, least, bits, rows);
        if (guess > rows / 32 || workers.Count > 1 && guess * workers.Count > rows / 4) return null;
        var parts = Math.Max(1, Math.Min(workers.Count, rows / workers.Bounds.GroupByTableRows));
        var found = new Keys[parts];
        workers.Each(parts, p =>
        {
            var (from, to) = (Workers.FirstOf(p, parts, rows), Workers.FirstOf(p + 1, parts, rows));
            var table = new Keys((int)Math.Min(guess, to - from));
            if (words is [var only])
            {
                var (low, turn) = (least[0], turns[0]);
                for (var i = from; i < to; i++) ids[i] = table.Of((uint)(only[i] ^ turn) - low, i);
            }
            else
            {
                for (var i = from; i < to; i++) ids[i] = table.Of(Key(words, turns, least, bits, i), i);
            }

            found[p] = table;
        });

        var (keys, first, maps) = Together(found, workers);

        // The groups are put in the order of their keys.
        var groups = keys.Length;
        var sorted = keys.ToArray();
        var order = Enumerable.Range(0, groups).ToArray();
        Order(sorted, order, total, workers.Bounds.SortFewRows);
        var rank = new int[groups];
        var firsts = new int[groups];
        for (var i = 0; i < groups; i++)
        {
            rank[order[i]] = i;
            firsts[i] = first[order[i]];
        }

        workers.Each(parts, p =>
        {
            var map = maps[p];
            var mine = map is null ? rank : new int[map.Length];
            if (map is not null)
                for (var i = 0; i < map.Length; i++)
                    mine[i] = rank[map[i]];
            var to = Workers.FirstOf(p + 1, parts, rows);
            for (var i = Workers.FirstOf(p, parts, rows); i < to; i++) ids[i] = mine[ids[i]];
        });
        return firsts;
    }

    /// <summary>
    /// The groups that the tables of all parts have, the first row of each, and for each part which of these each of its own is, or null
    /// if they are the same. Parts hold rows one after another, so the first part that has a key has its first row.
    /// </summary>
    static (ulong[] Keys, int[] Firsts, int[]?[] Maps) Together(Keys[] found, Workers workers)
    {
        var parts = found.Length;
        var maps = new int[]?[parts];
        if (parts == 1) return ([.. found[0].All], [.. found[0].Firsts], maps);
        var listed = found.Sum(f => f.All.Count);
        if (listed <= workers.Bounds.ListedKeys)
        {
            var all = found[0];
            for (var p = 1; p < parts; p++)
            {
                var mine = found[p];
                var map = maps[p] = new int[mine.All.Count];
                for (var i = 0; i < map.Length; i++) map[i] = all.Of(mine.All[i], mine.Firsts[i]);
            }

            return ([.. all.All], [.. all.Firsts], maps);
        }

        // Where there are many, each core puts together those of the keys that are its share by their hash.
        var shares = workers.Count;
        var merged = new Keys[shares];
        for (var p = 0; p < parts; p++) maps[p] = new int[found[p].All.Count];
        workers.Each(shares, share =>
        {
            var all = merged[share] = new Keys(listed / shares / parts * 2);
            for (var p = 0; p < parts; p++)
            {
                var (mine, map) = (found[p], maps[p]!);
                for (var i = 0; i < map.Length; i++)
                    if ((int)((mine.All[i] * 0xD6E8FEB86659FD93 >> 32) * (ulong)shares >> 32) == share)
                        map[i] = all.Of(mine.All[i], mine.Firsts[i]);
            }
        });
        var begins = new int[shares + 1];
        for (var share = 0; share < shares; share++) begins[share + 1] = begins[share] + merged[share].All.Count;
        var (keys, firsts) = (new ulong[begins[shares]], new int[begins[shares]]);
        workers.Each(shares, share =>
        {
            merged[share].All.CopyTo(keys, begins[share]);
            merged[share].Firsts.CopyTo(firsts, begins[share]);
        });
        workers.Each(parts, p =>
        {
            var (mine, map) = (found[p], maps[p]!);
            for (var i = 0; i < map.Length; i++) map[i] += begins[(int)((mine.All[i] * 0xD6E8FEB86659FD93 >> 32) * (ulong)shares >> 32)];
        });
        return (keys, firsts, maps);
    }

    /// <summary>Up to how many groups in all tables one core puts them together.</summary>

    /// <summary>Sorts keys with their numbers by their lowest bits.</summary>
    static void Order(ulong[] keys, int[] numbers, int size, int fewRows)
    {
        var below = 32 - BitOperations.LeadingZeroCount((uint)Math.Max(keys.Length - 1, 1));
        if (size + below > 64)
        {
            Array.Sort(keys, numbers);
            return;
        }

        var packed = new long[keys.Length];
        for (var i = 0; i < keys.Length; i++) packed[i] = (long)(keys[i] << below | (uint)numbers[i]);
        var shifts = Sorting.Shifts(below, size, Sorting.MostBits);
        var other = new long[keys.Length];
        Sorting.SortNear(packed, other, shifts, new int[(shifts.Length - 1) * (1 << Sorting.MostBits)], fewRows);
        var result = shifts.Length % 2 == 0 ? other : packed;
        for (var i = 0; i < keys.Length; i++) numbers[i] = (int)(result[i] & (1L << below) - 1);
    }
}
