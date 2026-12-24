using System.Numerics;
using System.Runtime.InteropServices;

namespace Canopy.Cpu;

/// <summary>
/// Closures as rows of bits (Fan and others, "Scaling-Up In-Memory Datalog Processing", arXiv 1812.03975). Places that lead to each other are one node,
/// and nodes are gone through after those that they need, so each row of bits is computed once and a link costs one operation for 64 facts at a time.
/// Cores do not wait for each other: each has a share of the bits, and goes through all nodes by itself.
/// </summary>
static class Closing
{
    /// <summary>
    /// The least links, links for each place, and facts that there could be, for which rows of bits are taken. A graph with several links for each place leads from
    /// most places to most, so it has about as many facts as there are starts times places, each of which takes far more than a bit. With fewer links the
    /// facts stay few.
    /// </summary>
    public const int FewestLinks = 1 << 10, LinksForPlace = 2, FewestFacts = 1 << 16;

    /// <summary>The most words that all links together may cost. Larger closures are often sparse, and then most of these words would be empty.</summary>
    const long MostWork = 1L << 31;

    /// <summary>The most words of bits.</summary>
    const long MostWords = 1L << 25;

    /// <summary>Which of the values of some columns there are, numbered in their order, and the number of each row's.</summary>
    static (int[] Values, int[][] Numbers) Number((int[] Values, int Rows)[] columns, int turned, Workers workers)
    {
        var sign = (uint)turned << 31;
        var total = columns.Sum(c => c.Rows);
        var (least, most) = (uint.MaxValue, 0u);
        foreach (var (values, rows) in columns)
            for (var i = 0; i < rows; i++)
            {
                var key = (uint)values[i] ^ sign;
                (least, most) = (Math.Min(least, key), Math.Max(most, key));
            }

        var numbers = columns.Select(c => new int[c.Rows]).ToArray();
        if (total == 0) return ([], numbers);
        if (most - least < 4L * total + 1024)
        {
            var places = new int[most - least + 1];
            foreach (var (values, rows) in columns)
                for (var i = 0; i < rows; i++)
                    places[((uint)values[i] ^ sign) - least] = 1;
            var found = new List<int>();
            for (var i = 0; i < places.Length; i++)
                if (places[i] != 0)
                {
                    places[i] = found.Count;
                    found.Add((int)(((uint)i + least) ^ sign));
                }

            for (var c = 0; c < columns.Length; c++)
            {
                var (values, rows) = columns[c];
                var own = numbers[c];
                workers.For(rows, (_, from, to) =>
                {
                    for (var i = from; i < to; i++) own[i] = places[((uint)values[i] ^ sign) - least];
                });
            }

            return ([.. found], numbers);
        }

        var keys = new uint[total];
        var at = 0;
        foreach (var (values, rows) in columns)
            for (var i = 0; i < rows; i++)
                keys[at++] = (uint)values[i] ^ sign;
        Array.Sort(keys);
        var count = 1;
        for (var i = 1; i < total; i++)
            if (keys[i] != keys[count - 1])
                keys[count++] = keys[i];
        for (var c = 0; c < columns.Length; c++)
        {
            var (values, rows) = columns[c];
            var own = numbers[c];
            workers.For(rows, (_, from, to) =>
            {
                for (var i = from; i < to; i++) own[i] = Array.BinarySearch(keys, 0, count, (uint)values[i] ^ sign);
            });
        }

        var result = new int[count];
        for (var i = 0; i < count; i++) result[i] = (int)(keys[i] ^ sign);
        return (result, numbers);
    }

    /// <summary>
    /// Whether links begin and lead to more places than that. It is found out without numbering them, and most graphs with few links for each
    /// place are done with after the first of their links.
    /// </summary>
    static bool HasManyPlaces(int[] from, int[] to, int links, int most)
    {
        var (least, largest) = (int.MaxValue, int.MinValue);
        for (var i = 0; i < links; i++) (least, largest) = (Math.Min(least, Math.Min(from[i], to[i])), Math.Max(largest, Math.Max(from[i], to[i])));
        var range = (long)largest - least + 1;
        if (range <= most || range > 1L << 26) return false;
        var seen = new ulong[(range + 63) / 64];
        var found = 0;
        for (var i = 0; i < links; i++)
        {
            foreach (var place in (ReadOnlySpan<uint>)[(uint)(from[i] - least), (uint)(to[i] - least)])
            {
                var bit = 1UL << (int)place;
                if ((seen[place >> 6] & bit) == 0) (seen[place >> 6], found) = (seen[place >> 6] | bit, found + 1);
            }

            if (found > most) return true;
        }

        return false;
    }

    /// <summary>The nodes that each node needs.</summary>
    static (int[] Starts, int[] Members) Lists(int[] node, int[] needed, int count, int nodes)
    {
        var starts = new int[nodes + 1];
        for (var i = 0; i < count; i++)
            if (node[i] != needed[i]) starts[node[i] + 1]++;
        for (var n = 0; n < nodes; n++) starts[n + 1] += starts[n];
        var (members, next) = (new int[starts[nodes]], starts.AsSpan(0, nodes).ToArray());
        for (var i = 0; i < count; i++)
            if (node[i] != needed[i]) members[next[node[i]]++] = needed[i];
        return (starts, members);
    }

    /// <summary>
    /// All facts of a closure, in the order of their first column and then their second, or null if the numbers do not call for bits.
    /// </summary>
    /// <param name="isKeptFirst">Whether the column that stays the same is the first one.</param>
    /// <param name="kept">The column that stays of the facts found before, and <paramref name="moved"/> the other one.</param>
    public static (int[] First, int[] Second)? Find(
        bool isKeptFirst, int[] kept, int[] moved, int before, int[] from, int[] to, int links, int keptSign, int movedSign, long memory, Workers workers, Arrays arrays)
    {
        if (links < FewestLinks || before == 0 || HasManyPlaces(from, to, links, links / LinksForPlace)) return null;
        var (starts, startNumbers) = Number([(kept, before)], keptSign, workers);
        var (places, numbers) = Number([(from, links), (to, links), (moved, before)], movedSign, workers);
        var (startCount, placeCount) = (starts.Length, places.Length);
        if (links < (long)LinksForPlace * placeCount || (long)startCount * placeCount < FewestFacts) return null;

        // Each start has a row of bits at least, if not one of its own then in the node of a place, so this is told before nodes are found.
        if (((long)(isKeptFirst ? placeCount : startCount) + 63) / 64 * (isKeptFirst ? startCount : 1) > Math.Min(MostWords, memory / 64)) return null;
        var (fromPlaces, toPlaces, movedPlaces) = (numbers[0], numbers[1], numbers[2]);

        // Places that lead to each other are one node.
        var group = new int[placeCount];
        Components.Find(fromPlaces, toPlaces, links, group, placeCount, workers, arrays);
        var numbered = new int[placeCount];
        var groups = 0;
        for (var p = 0; p < placeCount; p++)
            if (group[p] == p) numbered[p] = groups++;
        var groupOf = new int[placeCount];
        for (var p = 0; p < placeCount; p++) groupOf[p] = numbered[group[p]];

        // Whoever begins with a value of the first column needs others. If that is a place, it reaches what those after it do, and itself. If it is a
        // start, that is a node of its own, which leads where its places do. Otherwise a place is reached by the starts of all before it.
        var nodes = groups + (isKeptFirst ? startCount : 0);
        var bitCount = isKeptFirst ? placeCount : startCount;
        var items = isKeptFirst ? startCount : placeCount;
        var words = (bitCount + 63) / 64;
        var edges = links + (isKeptFirst ? before : 0);
        if ((long)words * nodes > Math.Min(MostWords, memory / 64) || (long)words * (nodes + edges + items) > MostWork) return null;
        var (node, needed) = (new int[edges], new int[edges]);
        workers.For(links, (_, begin, end) =>
        {
            for (var i = begin; i < end; i++)
            {
                var (one, other) = (groupOf[fromPlaces[i]], groupOf[toPlaces[i]]);
                (node[i], needed[i]) = isKeptFirst ? (one, other) : (other, one);
            }
        });
        if (isKeptFirst)
            for (var i = 0; i < before; i++)
                (node[links + i], needed[links + i]) = (groups + startNumbers[0][i], groupOf[movedPlaces[i]]);
        var (needs, members) = Lists(node, needed, edges, nodes);
        var (users, usedBy) = Lists(needed, node, edges, nodes);

        // Each node comes after those that it needs.
        var order = new int[nodes];
        var left = new int[nodes];
        var ready = 0;
        for (var n = 0; n < nodes; n++)
        {
            left[n] = needs[n + 1] - needs[n];
            if (left[n] == 0) order[ready++] = n;
        }

        for (var at = 0; at < ready; at++)
            for (var u = users[order[at]]; u < users[order[at] + 1]; u++)
                if (--left[usedBy[u]] == 0)
                    order[ready++] = usedBy[u];

        var bits = new ulong[(long)words * nodes];
        if (isKeptFirst)
            for (var p = 0; p < placeCount; p++) bits[(long)groupOf[p] * words + p / 64] |= 1UL << p;
        else
            for (var i = 0; i < before; i++) bits[(long)groupOf[movedPlaces[i]] * words + startNumbers[0][i] / 64] |= 1UL << startNumbers[0][i];

        // A share of the words for each core. A line of memory belongs to one.
        var shares = (int)Math.Min(workers.Count, Math.Max(1, (long)words * (nodes + edges) / (1 << 14)));
        shares = Math.Min(shares, (words + 7) / 8);
        workers.Each(shares, share =>
        {
            var lines = (words + 7) / 8;
            var low = Math.Min(words, (int)((long)lines * share / shares) * 8);
            var high = Math.Min(words, (int)((long)lines * (share + 1) / shares) * 8);
            var length = high - low;
            if (length == 0) return;
            foreach (var n in order)
            {
                var own = bits.AsSpan((int)((long)n * words) + low, length);
                for (var m = needs[n]; m < needs[n + 1]; m++) Or(own, bits.AsSpan((int)((long)members[m] * words) + low, length));
            }
        });

        // The facts of each item, and where they go.
        var itemNode = new Func<int, int>(i => isKeptFirst ? groups + i : groupOf[i]);
        var itemValues = isKeptFirst ? starts : places;
        var bitValues = isKeptFirst ? places : starts;
        var counts = new long[items];
        workers.For(items, (_, begin, end) =>
        {
            for (var i = begin; i < end; i++)
            {
                var count = 0L;
                foreach (var word in bits.AsSpan((int)((long)itemNode(i) * words), words)) count += BitOperations.PopCount(word);
                counts[i] = count;
            }
        });
        var total = Workers.Accumulate(counts);
        if (total > Array.MaxLength || total * 8 > memory) return null;
        var (first, second) = (new int[total], new int[total]);
        workers.For(items, (_, begin, end) =>
        {
            for (var i = begin; i < end; i++)
            {
                var at = (int)counts[i];
                var value = itemValues[i];
                var row = bits.AsSpan((int)((long)itemNode(i) * words), words);
                for (var w = 0; w < row.Length; w++)
                    for (var word = row[w]; word != 0; word &= word - 1)
                    {
                        first[at] = value;
                        second[at++] = bitValues[w * 64 + BitOperations.TrailingZeroCount(word)];
                    }
            }
        });
        return (first, second);
    }

    static void Or(Span<ulong> own, ReadOnlySpan<ulong> other)
    {
        var i = 0;
        for (; i <= own.Length - Vector<ulong>.Count; i += Vector<ulong>.Count) (new Vector<ulong>(own[i..]) | new Vector<ulong>(other[i..])).CopyTo(own[i..]);
        for (; i < own.Length; i++) own[i] |= other[i];
    }
}
