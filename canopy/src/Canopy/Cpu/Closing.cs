using System.Numerics;
using System.Runtime.InteropServices;

namespace Canopy.Cpu;

/// <summary>
/// Closures as rows of bits (Fan and others, "Scaling-Up In-Memory Datalog Processing", arXiv 1812.03975). Places that lead to each other are one node,
/// and nodes are gone through after those that they need, so each row of bits is computed once and a link costs one operation for 64 facts at a time.
/// A row has a bit for each place or start of the part of the links that its node is in, see the parts. A part is one core's work from its strong
/// groups to its rows, and only where rows are long is each core given a share of their words.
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

    /// <summary>How many words a line of memory has, and the most words of a row whose part is one core's alone.</summary>
    const int Line = 8, MostWordsAlone = 4 * Line;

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
    static bool HasManyPlaces(int[] from, int[] to, int links, int most, Workers workers)
    {
        if (workers.PartsOf(links) > 1) return HasManyPlacesTogether(from, to, links, most, workers);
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

    /// <summary>
    /// All facts of a closure, in the order of their first column and then their second, or null if the numbers do not call for bits.
    /// </summary>
    /// <param name="isKeptFirst">Whether the column that stays the same is the first one.</param>
    /// <param name="kept">The column that stays of the facts found before, and <paramref name="moved"/> the other one.</param>
    public static (int[] First, int[] Second)? Find(
        bool isKeptFirst, int[] kept, int[] moved, int before, int[] from, int[] to, int links, int keptSign, int movedSign, long memory, Workers workers, Arrays arrays)
    {
        if (links < workers.Bounds.CloseLinks || before == 0 || HasManyPlaces(from, to, links, links / LinksForPlace, workers)) return null;
        var (starts, startNumbers) = Number([(kept, before)], keptSign, workers);
        var (places, numbers) = Number([(from, links), (to, links), (moved, before)], movedSign, workers);
        var (startCount, placeCount) = (starts.Length, places.Length);
        if (links < (long)LinksForPlace * placeCount) return null;
        var (fromPlaces, toPlaces, movedPlaces) = (numbers[0], numbers[1], numbers[2]);

        // Where one part holds nearly all, all is taken as one part: no link leads out of that either, rows are hardly longer, and whatever is
        // numbered or listed part by part is where it was.
        var isOne = IsNearlyOnePart(fromPlaces, toPlaces, links, placeCount);
        var (part, facts) = isOne ? (new int[placeCount + startCount], (long)placeCount * startCount)
            : Parts(fromPlaces, toPlaces, links, startNumbers[0], movedPlaces, before, placeCount, startCount, workers);

        // Setting up rows of bits costs each link some, whatever the rows are. So this alone says rounds where the bound is under some 0.6 facts a
        // link, which only few starts give: nothing cheaper than the parts is looked at first, for graphs like that are rare here.
        var setup = (double)workers.Bounds.CloseSetup * links;
        if (setup >= (double)workers.Bounds.ClosePrice * facts) return null;

        // From here on a part is one core's work: its places lie together, numbered in their order behind those of the parts before it, and so do its
        // starts. A row has a bit for each place, or each start, of its own part only, numbered among those in the order of their values.
        var (placeBegins, placeSpot) = Grouped(part.AsSpan(0, placeCount), part.Length);
        var (startBegins, startSpot) = Grouped(part.AsSpan(placeCount, startCount), part.Length);
        var bitCount = isKeptFirst ? placeCount : startCount;
        var firstOfBits = isKeptFirst ? 0 : placeCount;
        var (begins, spotOfBit) = isKeptFirst ? (placeBegins, placeSpot) : (startBegins, startSpot);

        // What each bit stands for lies in the order of the bits, so that a fact is written with one look.
        var bitValues = isKeptFirst ? places : starts;
        var (local, laid) = (new int[bitCount], new int[bitCount]);
        workers.For(bitCount, (_, begin, end) =>
        {
            for (var i = begin; i < end; i++)
            {
                local[i] = spotOfBit[i] - begins[part[firstOfBits + i]];
                laid[spotOfBit[i]] = bitValues[i];
            }
        });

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
        var costs = new long[workers.PartsOf(links)];
        workers.For(links, (some, begin, end) =>
        {
            var own = 0L;
            for (var i = begin; i < end; i++) own += wide[part[fromPlaces[i]]];
            costs[some] = own;
        });
        var cost = Workers.Accumulate(costs);
        if (isKeptFirst)
            for (var i = 0; i < before; i++) cost += wide[part[movedPlaces[i]]];
        if (setup + cost >= (double)workers.Bounds.ClosePrice * facts) return null;

        // Who needs whom: a place needs those that its links lead to where the first column is kept, and otherwise those whose links lead to it.
        // Both are listed by where the places lie, and so are the facts found before, by the place of the moving column.
        var (ones, others) = isKeptFirst ? (fromPlaces, toPlaces) : (toPlaces, fromPlaces);
        var (needs, needed) = Gather(Spots(ones, links), Spots(others, links), links, placeCount, workers);
        var (factBegins, facts_) = Gather(Spots(movedPlaces, before), Numbered(before), before, placeCount, workers);

        int[] Spots(int[] of, int count)
        {
            if (isOne) return of;
            var spots = new int[count];
            workers.For(count, (_, begin, end) =>
            {
                for (var i = begin; i < end; i++) spots[i] = placeSpot[of[i]];
            });
            return spots;
        }

        int[] Numbered(int count)
        {
            var numbers_ = new int[count];
            workers.For(count, (_, begin, end) =>
            {
                for (var i = begin; i < end; i++) numbers_[i] = i;
            });
            return numbers_;
        }

        // Each part has room for a row for each of its places, of which places that lead to each other share one, and where the first column is kept
        // for a row for each of its starts.
        var rowBegins = new long[part.Length + 1];
        for (var p = 0; p < part.Length; p++)
            rowBegins[p + 1] = rowBegins[p] + (long)wide[p] * (placeBegins[p + 1] - placeBegins[p] + (isKeptFirst ? startBegins[p + 1] - startBegins[p] : 0));
        var all = rowBegins[part.Length];
        if (all > Math.Min(MostWords, memory / 64) || all + cost > MostWork) return null;
        var bits = new ulong[all];

        // The row of each node is that of the first of its places that were found to lead to each other, and nodes come after those that they need.
        var node = new int[placeCount];
        var members = new int[placeCount];
        var nodeCounts = new int[part.Length];
        var items = isKeptFirst ? startCount : placeCount;
        var counts = new long[items];
        var itemRows = new int[items];
        var itemParts = new int[items];
        var (seen, low, open, path, at) = (new int[placeCount], new int[placeCount], new int[placeCount], new int[placeCount], new int[placeCount]);
        var placeOf = new int[placeCount];
        for (var p = 0; p < placeCount; p++) placeOf[placeSpot[p]] = p;
        var startOf = new int[startCount];
        for (var s = 0; s < startCount; s++) startOf[startSpot[s]] = s;

        // Parts in chunks of about the same number of links, several for each core.
        var share = Math.Max(1, (links + before) / (workers.Count * 8));
        List<int> chunks = [0];
        for (var (p, filled) = (0, 0); p < part.Length; p++)
        {
            if (placeBegins[p + 1] > placeBegins[p]) filled += needs[placeBegins[p + 1]] - needs[placeBegins[p]] + factBegins[placeBegins[p + 1]] - factBegins[placeBegins[p]];
            if (filled < share && p + 1 < part.Length) continue;
            chunks.Add(p + 1);
            filled = 0;
        }

        workers.Each(chunks.Count - 1, chunk =>
        {
            for (var p = chunks[chunk]; p < chunks[chunk + 1]; p++)
            {
                if (wide[p] == 0) continue;
                Condense(p);
                if (wide[p] > MostWordsAlone) continue;
                Spread(p, 0, wide[p]);
                Count(p);
            }
        });

        // Long rows are divided: each core goes through all nodes with its own share of the words.
        for (var p = 0; p < part.Length; p++)
        {
            if (wide[p] <= MostWordsAlone) continue;
            var width = wide[p];
            var shares = (int)Math.Min(workers.Count, Math.Max(1, (long)width * (needs[placeBegins[p + 1]] - needs[placeBegins[p]] + 1) / workers.Bounds.CloseShare));
            shares = Math.Min(shares, (width + Line - 1) / Line);
            var lines = (width + Line - 1) / Line;
            var long_ = p;
            workers.Each(shares, one => Spread(long_, Math.Min(width, (int)((long)lines * one / shares) * Line), Math.Min(width, (int)((long)lines * (one + 1) / shares) * Line)));
            Count(p);
        }

        // The facts of each item, and where they go.
        var itemValues = isKeptFirst ? starts : places;
        var total = Workers.Accumulate(counts);
        if (total > Array.MaxLength || total * 8 > memory) return null;
        var (first, second) = (new int[total], new int[total]);
        workers.For(items, (_, begin, end) =>
        {
            for (var i = begin; i < end; i++)
            {
                var of = itemParts[i];
                var to_ = (int)counts[i];
                var until = i + 1 < items ? (int)counts[i + 1] : (int)total;
                if (to_ == until) continue;
                first.AsSpan(to_, until - to_).Fill(itemValues[i]);
                var values = laid.AsSpan(begins[of], begins[of + 1] - begins[of]);
                var row = bits.AsSpan(itemRows[i], wide[of]);
                for (var w = 0; w < row.Length; w++)
                    for (var word = row[w]; word != 0; word &= word - 1) second[to_++] = values[w * 64 + BitOperations.TrailingZeroCount(word)];
            }
        });
        return (first, second);

        // Places that lead to each other are one node (Tarjan, "Depth-First Search and Linear Graph Algorithms", 1972), which comes to be after all
        // that it needs.
        void Condense(int p)
        {
            var (from_, end) = (placeBegins[p], placeBegins[p + 1]);
            var (time, depth, onStack, done, found) = (0, 0, 0, from_, from_);
            for (var root = from_; root < end; root++)
            {
                if (seen[root] != 0) continue;
                Enter(root);
                while (depth > 0)
                {
                    var one = path[from_ + depth - 1];
                    if (at[one] < needs[one + 1])
                    {
                        var other = needed[at[one]++];
                        if (seen[other] == 0) Enter(other);
                        else if (node[other] < 0) low[one] = Math.Min(low[one], seen[other]);
                        continue;
                    }

                    depth--;
                    if (depth > 0) low[path[from_ + depth - 1]] = Math.Min(low[path[from_ + depth - 1]], low[one]);
                    if (low[one] != seen[one]) continue;
                    int last;
                    do
                    {
                        last = open[from_ + --onStack];
                        node[last] = found;
                        members[done++] = last;
                    }
                    while (last != one);
                    found++;
                }
            }

            nodeCounts[p] = found - from_;

            void Enter(int place)
            {
                seen[place] = low[place] = ++time;
                node[place] = -1;
                at[place] = needs[place];
                path[from_ + depth++] = place;
                open[from_ + onStack++] = place;
            }
        }

        // Where the row of a node, and of a start, begins.
        int RowOf(int p, int of) => (int)(rowBegins[p] + (long)wide[p] * (of - placeBegins[p]));

        int RowOfStart(int p, int spot) => (int)(rowBegins[p] + (long)wide[p] * (placeBegins[p + 1] - placeBegins[p] + spot - startBegins[p]));

        // Some words of all rows of a part: what is there at first, and then what each node needs.
        void Spread(int p, int lower, int upper)
        {
            if (upper <= lower) return;
            var (from_, end, width) = (placeBegins[p], placeBegins[p + 1], upper - lower);
            if (isKeptFirst)
                for (var place = from_; place < end; place++)
                {
                    var bit = local[placeOf[place]];
                    if (bit / 64 >= lower && bit / 64 < upper) bits[RowOf(p, node[place]) + bit / 64] |= 1UL << bit;
                }
            else
                for (var i = factBegins[from_]; i < factBegins[end]; i++)
                {
                    var bit = local[startNumbers[0][facts_[i]]];
                    if (bit / 64 >= lower && bit / 64 < upper) bits[RowOf(p, node[placeSpot[movedPlaces[facts_[i]]]]) + bit / 64] |= 1UL << bit;
                }

            // The places of a node are listed together, in the order of the nodes.
            for (var m = from_; m < end; m++)
            {
                var place = members[m];
                var own = bits.AsSpan(RowOf(p, node[place]) + lower, width);
                for (var i = needs[place]; i < needs[place + 1]; i++)
                    if (node[needed[i]] != node[place])
                        Or(own, bits.AsSpan(RowOf(p, node[needed[i]]) + lower, width));
            }

            if (!isKeptFirst) return;
            for (var i = factBegins[from_]; i < factBegins[end]; i++)
            {
                var fact = facts_[i];
                Or(bits.AsSpan(RowOfStart(p, startSpot[startNumbers[0][fact]]) + lower, width), bits.AsSpan(RowOf(p, node[placeSpot[movedPlaces[fact]]]) + lower, width));
            }
        }

        // How many facts each item of a part has, and which row says which.
        void Count(int p)
        {
            var (from_, end) = isKeptFirst ? (startBegins[p], startBegins[p + 1]) : (placeBegins[p], placeBegins[p + 1]);
            for (var spot = from_; spot < end; spot++)
            {
                var item = isKeptFirst ? startOf[spot] : placeOf[spot];
                var row = isKeptFirst ? RowOfStart(p, spot) : RowOf(p, node[spot]);
                var count = 0L;
                foreach (var word in bits.AsSpan(row, wide[p])) count += BitOperations.PopCount(word);
                (counts[item], itemRows[item], itemParts[item]) = (count, row, p);
            }
        }
    }

    /// <summary>The same by all cores, which go through all links: each marks the places that it sees.</summary>
    static bool HasManyPlacesTogether(int[] from, int[] to, int links, int most, Workers workers)
    {
        var (lows, highs) = (new int[workers.PartsOf(links)], new int[workers.PartsOf(links)]);
        workers.For(links, (part, begin, end) =>
        {
            var (low, high) = (int.MaxValue, int.MinValue);
            for (var i = begin; i < end; i++) (low, high) = (Math.Min(low, Math.Min(from[i], to[i])), Math.Max(high, Math.Max(from[i], to[i])));
            (lows[part], highs[part]) = (low, high);
        });
        var least = lows.Min();
        var range = (long)highs.Max() - least + 1;
        if (range <= most || range > 1L << 26) return false;
        var seen = new byte[range];
        workers.For(links, (_, begin, end) =>
        {
            for (var i = begin; i < end; i++) seen[from[i] - least] = seen[to[i] - least] = 1;
        });
        var counts = new long[workers.PartsOf((int)range)];
        workers.For((int)range, (part, begin, end) => counts[part] = seen.AsSpan(begin, end - begin).Count((byte)1));
        return Workers.Accumulate(counts) > most;
    }

    /// <summary>
    /// Lists values by their keys, which are less than the rows: where each key's begin, and the values, key by key. Cores count and write by themselves,
    /// first into a few hundred ranges of keys, and then each range is one core's to order by key, so that no counter is shared.
    /// </summary>
    static (int[] Begins, int[] Members) Gather(int[] keys, int[] values, int count, int rows, Workers workers)
    {
        var (begins, members) = (new int[rows + 1], new int[count]);
        var parts = workers.PartsOf(count);
        if (parts == 1)
        {
            for (var i = 0; i < count; i++) begins[keys[i] + 1]++;
            for (var k = 0; k < rows; k++) begins[k + 1] += begins[k];
            var next = begins.AsSpan(0, rows).ToArray();
            for (var i = 0; i < count; i++) members[next[keys[i]]++] = values[i];
            return (begins, members);
        }

        var shift = Math.Max(0, 32 - BitOperations.LeadingZeroCount((uint)Math.Max(rows - 1, 1)) - 9);
        var ranges = (Math.Max(rows - 1, 0) >> shift) + 1;
        var cursors = new int[parts * ranges];
        workers.For(count, (part, from, to) =>
        {
            var own = cursors.AsSpan(part * ranges, ranges);
            for (var i = from; i < to; i++) own[keys[i] >> shift]++;
        });
        var rangeBegins = new int[ranges + 1];
        for (var (range, sum) = (0, 0); range < ranges; range++)
        {
            for (var part = 0; part < parts; part++) (cursors[part * ranges + range], sum) = (sum, sum + cursors[part * ranges + range]);
            rangeBegins[range + 1] = sum;
        }

        var (byKey, byValue) = (new int[count], new int[count]);
        workers.For(count, (part, from, to) =>
        {
            var own = cursors.AsSpan(part * ranges, ranges);
            for (var i = from; i < to; i++)
            {
                var at = own[keys[i] >> shift]++;
                (byKey[at], byValue[at]) = (keys[i], values[i]);
            }
        });
        workers.Each(ranges, range =>
        {
            var (low, high) = (range << shift, (int)Math.Min(rows, (long)(range + 1) << shift));
            var next = new int[high - low + 1];
            for (var i = rangeBegins[range]; i < rangeBegins[range + 1]; i++) next[byKey[i] - low + 1]++;
            next[0] = rangeBegins[range];
            for (var k = 0; k < high - low; k++) begins[low + k + 1] = next[k + 1] += next[k];
            for (var i = rangeBegins[range]; i < rangeBegins[range + 1]; i++) members[next[byKey[i] - low]++] = byValue[i];
        });
        return (begins, members);
    }

    /// <summary>The most places for which it is asked whether one part holds nearly all: beyond them the parts cost little against the rest.</summary>
    const int MostPlacesAsked = 1 << 18;

    /// <summary>
    /// Whether one part holds nearly all places, as far as about two links a place say, spread over all, and then some places spread over all
    /// (Sutton, Ben-Nun and Barak, "Optimizing Parallel Graph Connectivity Computation via Subgraph Sampling", 2018).
    /// </summary>
    static bool IsNearlyOnePart(int[] from, int[] to, int links, int places)
    {
        if (places > MostPlacesAsked || places == 0) return false;
        var part = new int[places];
        for (var i = 0; i < places; i++) part[i] = i;
        for (var (i, apart) = (0, Math.Max(1, links / (2 * places))); i < links; i += apart)
        {
            var (one, other) = (Root(from[i]), Root(to[i]));
            if (one != other) part[Math.Max(one, other)] = Math.Min(one, other);
        }

        var roots = new int[Math.Min(places, 1024)];
        for (var i = 0; i < roots.Length; i++) roots[i] = Root((int)((long)i * places / roots.Length));
        Array.Sort(roots);
        var (longest, run) = (0, 0);
        for (var i = 0; i < roots.Length; i++)
        {
            run = i > 0 && roots[i] == roots[i - 1] ? run + 1 : 1;
            longest = Math.Max(longest, run);
        }

        return longest * 16 >= roots.Length * 15;

        int Root(int of)
        {
            while (part[of] != of) of = part[of] = part[part[of]];
            return of;
        }
    }

    /// <summary>Where the things of each part begin, one part after another, and the spot of each thing there, in their order.</summary>
    static (int[] Begins, int[] Spot) Grouped(ReadOnlySpan<int> parts, int most)
    {
        var begins = new int[most + 1];
        foreach (var p in parts) begins[p + 1]++;
        for (var p = 0; p < most; p++) begins[p + 1] += begins[p];
        var (next, spot) = (begins.AsSpan(0, most).ToArray(), new int[parts.Length]);
        for (var i = 0; i < parts.Length; i++) spot[i] = next[parts[i]]++;
        return (begins, spot);
    }

    static void Or(Span<ulong> own, ReadOnlySpan<ulong> other)
    {
        var i = 0;
        for (; i <= own.Length - Vector<ulong>.Count; i += Vector<ulong>.Count) (new Vector<ulong>(own[i..]) | new Vector<ulong>(other[i..])).CopyTo(own[i..]);
        for (; i < own.Length; i++) own[i] |= other[i];
    }
}
