using System.Numerics;
using System.Runtime.InteropServices;

namespace Canopy.Cpu;

/// <summary>
/// Closures as rows of bits (Fan and others, "Scaling-Up In-Memory Datalog Processing", arXiv 1812.03975). Places that lead to each other are one node,
/// and nodes are gone through after those that they need, so each row of bits is computed once and a link costs one operation for 64 facts at a time.
/// A row has a bit for each place or start of the part of the links that its node is in, see the parts. Cores do not wait for each other: each has a
/// share of the bits, or of the parts where rows are short, and goes through the nodes by itself.
/// </summary>
static class Closing
{
    /// <summary>
    /// The least links for each place for which rows of bits are taken: with fewer the facts stay few. Whether there could be facts enough is told by the
    /// parts that the links join, see <see cref="Parts"/>.
    /// </summary>
    public const int LinksForPlace = 2;

    /// <summary>The most words that all links together may cost. Larger closures are often sparse, and then most of these words would be empty.</summary>
    const long MostWork = 1L << 31;

    /// <summary>The most words of bits.</summary>
    const long MostWords = 1L << 25;

    /// <summary>How many words a line of memory has. A row no longer is not divided among cores.</summary>
    const int Line = 8;

    /// <summary>Which of the values of some columns there are, numbered in their order, and the number of each row's.</summary>
    static (int[] Values, int[][] Numbers) Number((int[] Values, int Rows)[] columns, int turned, Workers workers)
    {
        var sign = (uint)turned << 31;
        var total = columns.Sum(c => c.Rows);
        var (least, most) = (uint.MaxValue, 0u);
        foreach (var (values, rows) in columns)
        {
            var (lows, highs) = (new uint[workers.PartsOf(rows)], new uint[workers.PartsOf(rows)]);
            workers.For(rows, (part, from, to) =>
            {
                var (low, high) = (uint.MaxValue, 0u);
                for (var i = from; i < to; i++)
                {
                    var key = (uint)values[i] ^ sign;
                    (low, high) = (Math.Min(low, key), Math.Max(high, key));
                }

                (lows[part], highs[part]) = (low, high);
            });
            if (rows > 0) (least, most) = (Math.Min(least, lows.Min()), Math.Max(most, highs.Max()));
        }

        var numbers = columns.Select(c => new int[c.Rows]).ToArray();
        if (total == 0) return ([], numbers);
        if (most - least < 4L * total + 1024)
        {
            var places = new int[most - least + 1];
            foreach (var (values, rows) in columns)
                workers.For(rows, (_, from, to) =>
                {
                    for (var i = from; i < to; i++) places[((uint)values[i] ^ sign) - least] = 1;
                });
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

    /// <summary>
    /// Which part each place and then each start is in: what is joined by links, or by facts found before, is in one part, named by the least in it. No
    /// fact leads out of a part, so a closure has at most as many facts as the starts of each part times its places, all added. That is exact where
    /// each place of a part is reached by each of its starts, as in clusters and dense graphs, twice too much for a long chain, and far too much
    /// where many starts each reach little of one large part.
    /// </summary>
    static (int[] Part, long Facts) Parts(int[] from, int[] to, int links, int[] starts, int[] moved, int before, int places, int startCount, Workers workers)
    {
        // A start is a row of its own behind the places, joined to the places that it has facts with.
        var (ones, others) = (new int[links + before], new int[links + before]);
        workers.For(links + before, (_, begin, end) =>
        {
            for (var i = begin; i < end; i++)
                (ones[i], others[i]) = i < links ? (from[i], to[i]) : (places + starts[i - links], moved[i - links]);
        });
        var part = new int[places + startCount];
        Components.Unite(ones, others, links + before, part, part.Length, workers);
        var (placesOf, startsOf) = (new int[part.Length], new int[part.Length]);
        for (var i = 0; i < part.Length; i++) (i < places ? placesOf : startsOf)[part[i]]++;
        var facts = 0L;
        for (var i = 0; i < part.Length; i++) facts += (long)placesOf[i] * startsOf[i];
        return (part, facts);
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
        if (links < workers.Bounds.CloseLinks || before == 0 || HasManyPlaces(from, to, links, links / LinksForPlace)) return null;
        var (starts, startNumbers) = Number([(kept, before)], keptSign, workers);
        var (places, numbers) = Number([(from, links), (to, links), (moved, before)], movedSign, workers);
        var (startCount, placeCount) = (starts.Length, places.Length);
        if (links < (long)LinksForPlace * placeCount) return null;
        var (fromPlaces, toPlaces, movedPlaces) = (numbers[0], numbers[1], numbers[2]);
        var (part, facts) = Parts(fromPlaces, toPlaces, links, startNumbers[0], movedPlaces, before, placeCount, startCount, workers);

        // Setting up rows of bits costs each link some, whatever the rows are, and much of it is one core's work. The rounds are divided among all, so a
        // fact costs them the less the more cores there are.
        var setup = (double)workers.Bounds.CloseSetup * links;
        var price = workers.Bounds.ClosePrice / (1 + (workers.Count - 1) / 3.0);
        if (setup >= price * facts) return null;

        // A row has a bit for each place, or each start, of its own part only. Those of a part are numbered among themselves, in the order of
        // their values, and listed one part after another, each at the number of its part.
        var bitCount = isKeptFirst ? placeCount : startCount;
        var firstOfBits = isKeptFirst ? 0 : placeCount;
        var begins = new int[part.Length + 1];
        for (var i = 0; i < bitCount; i++) begins[part[firstOfBits + i] + 1]++;
        for (var p = 0; p < part.Length; p++) begins[p + 1] += begins[p];
        var (local, listed, taken) = (new int[bitCount], new int[bitCount], begins.AsSpan(0, part.Length).ToArray());
        for (var i = 0; i < bitCount; i++)
        {
            var of = part[firstOfBits + i];
            local[i] = taken[of] - begins[of];
            listed[taken[of]++] = i;
        }

        // Where the bits are places, those of a part without starts are never read.
        var wide = new int[part.Length];
        for (var p = 0; p < part.Length; p++) wide[p] = (begins[p + 1] - begins[p] + 63) / 64;
        if (isKeptFirst)
        {
            var started = new bool[part.Length];
            for (var s = 0; s < startCount; s++) started[part[placeCount + s]] = true;
            for (var p = 0; p < part.Length; p++)
                if (!started[p])
                    wide[p] = 0;
        }

        // Rows of bits cost their words for every link. The rounds cost each fact.
        var cost = 0L;
        for (var i = 0; i < links; i++) cost += wide[part[fromPlaces[i]]];
        if (isKeptFirst)
            for (var i = 0; i < before; i++) cost += wide[part[movedPlaces[i]]];
        if (setup + cost >= price * facts) return null;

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
        var items = isKeptFirst ? startCount : placeCount;
        var edges = links + (isKeptFirst ? before : 0);
        var partOf = new int[nodes];
        for (var p = 0; p < placeCount; p++) partOf[groupOf[p]] = part[p];
        for (var s = 0; s < nodes - groups; s++) partOf[groups + s] = part[placeCount + s];

        // The rows of a part lie together.
        var offsets = new long[part.Length + 1];
        for (var n = 0; n < nodes; n++) offsets[partOf[n] + 1] += wide[partOf[n]];
        for (var p = 0; p < part.Length; p++) offsets[p + 1] += offsets[p];
        var all = offsets[part.Length];
        if (all > Math.Min(MostWords, memory / 64) || all + cost > MostWork) return null;
        var at = new int[nodes];
        for (var n = 0; n < nodes; n++)
        {
            at[n] = (int)offsets[partOf[n]];
            offsets[partOf[n]] += wide[partOf[n]];
        }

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
        var both = new (int[] Starts, int[] Members)[2];
        workers.Each(2, way => both[way] = way == 0 ? Lists(node, needed, edges, nodes) : Lists(needed, node, edges, nodes));
        var ((needs, members), (users, usedBy)) = (both[0], both[1]);

        // Each node comes after those that it needs.
        var order = new int[nodes];
        var left = new int[nodes];
        var ready = 0;
        for (var n = 0; n < nodes; n++)
        {
            left[n] = needs[n + 1] - needs[n];
            if (left[n] == 0) order[ready++] = n;
        }

        for (var next = 0; next < ready; next++)
            for (var u = users[order[next]]; u < users[order[next] + 1]; u++)
                if (--left[usedBy[u]] == 0)
                    order[ready++] = usedBy[u];

        var bits = new ulong[all];
        if (isKeptFirst)
            for (var p = 0; p < placeCount; p++)
            {
                if (wide[part[p]] != 0) bits[at[groupOf[p]] + local[p] / 64] |= 1UL << local[p];
            }
        else
            for (var i = 0; i < before; i++) bits[at[groupOf[movedPlaces[i]]] + local[startNumbers[0][i]] / 64] |= 1UL << local[startNumbers[0][i]];

        // Rows of a line of memory or less are not divided: each part with such rows is one core's. Longer ones have a share of the words for each.
        var shares = (int)Math.Min(workers.Count, Math.Max(1, (all + cost) / workers.Bounds.CloseShare));
        var owner = new int[part.Length];
        var narrow = 0;
        for (var p = 0; p < part.Length; p++)
            if (wide[p] is > 0 and <= Line)
                owner[p] = narrow++ % shares;
        workers.Each(shares, share =>
        {
            foreach (var n in order)
            {
                var of = partOf[n];
                var (low, high) = (0, wide[of]);
                if (high <= Line)
                {
                    if (owner[of] != share) continue;
                }
                else
                {
                    var lines = (high + Line - 1) / Line;
                    (low, high) = (Math.Min(high, (int)((long)lines * share / shares) * Line), Math.Min(high, (int)((long)lines * (share + 1) / shares) * Line));
                }

                if (high == low) continue;
                var own = bits.AsSpan(at[n] + low, high - low);
                for (var m = needs[n]; m < needs[n + 1]; m++) Or(own, bits.AsSpan(at[members[m]] + low, high - low));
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
                var n = itemNode(i);
                var count = 0L;
                foreach (var word in bits.AsSpan(at[n], wide[partOf[n]])) count += BitOperations.PopCount(word);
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
                var n = itemNode(i);
                var slot = (int)counts[i];
                var value = itemValues[i];
                var own = begins[partOf[n]];
                var row = bits.AsSpan(at[n], wide[partOf[n]]);
                for (var w = 0; w < row.Length; w++)
                    for (var word = row[w]; word != 0; word &= word - 1)
                    {
                        first[slot] = value;
                        second[slot++] = bitValues[listed[own + w * 64 + BitOperations.TrailingZeroCount(word)]];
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
