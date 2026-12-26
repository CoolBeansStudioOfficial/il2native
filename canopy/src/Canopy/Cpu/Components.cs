namespace Canopy.Cpu;

/// <summary>
/// Finds the groups of rows that lead to each other. On one core that is one walk through all links. Several cores first take
/// off rows that nothing leads to or that lead nowhere, which are in no group with others. Without them the same may be so
/// of the next, and in most graphs few rows are left after that. If many are, most of them tend to be in one group. So all
/// that one row with many links leads to and that leads to it comes next. Rounds split the rest: each row learns the highest row that leads to it and the highest one it leads to. If both are the same, the row is in the group of that
/// one. A link between rows that learned different things joins no group and is dropped. What leads to a row that leads
/// here leads here, so long chains take few rounds. Whatever little is left is finished by one walk through it. The order of
/// these steps is that of Slota, Rajamanickam and Madduri, "BFS and Coloring-Based Parallel Algorithms for Strongly Connected
/// Components and Related Problems", 2014.
/// </summary>
static class Components
{
    /// <summary>The fewest links that several cores split faster than one walks through them.</summary>

    /// <summary>How many rows a core goes through on its own before it shares what it has found.</summary>
    const int AtOnce = 1 << 10;

    /// <summary>After so many rounds all cores together have taken about as long as one would to walk through the links.</summary>
    const int MostRounds = 12;

    /// <summary>The mark of a row that one with many links leads to, or that leads to it.</summary>
    const int Reached = 2;

    /// <summary>
    /// From one part of all rows on, the links of what waits are counted, and from one part of all links on, rows look from the other
    /// end (the parts that Beamer and others give).
    /// </summary>
    const int MostWaiting = 24, FewerFromBehind = 14, MostWaves = 4;

    /// <summary>Rows that have no group yet, numbered anew, and the links between them.</summary>
    /// <param name="Starts">Where the links of each row begin.</param>
    /// <param name="From">The row of each link. Only for splitting.</param>
    /// <param name="Names">What each row was at first, or null if it is still called that.</param>
    sealed record Graph(int Rows, int[] Starts, int[]? From, int[] To, int[]? Names)
    {
        public int Links => Starts[Rows];

        public int NameOf(int row) => Names is null ? row : Names[row];
    }

    /// <summary>Gives each row the first row of its group. Links with an end that is not a row are left out.</summary>
    public static void Find(int[] from, int[] to, int links, int[] group, int rows, Workers workers, Arrays arrays)
    {
        workers.For(rows, (_, start, end) => Array.Fill(group, -1, start, end - start));
        var isDivided = workers.PartsOf(links) > 1;

        int[] sources, targets;
        if (isDivided && links > (long)workers.Bounds.SweptLinks * rows && TakeByPasses(from, to, links, group, rows, workers, arrays) is { } rest) (sources, targets, links) = rest;
        else
        {
            // A link that does not count has no key on either side.
            (sources, targets) = (arrays.Rent<int>(links), arrays.Rent<int>(links));
            workers.For(links, (_, start, end) =>
            {
                for (var i = start; i < end; i++)
                {
                    var counts = (uint)from[i] < (uint)rows && (uint)to[i] < (uint)rows && from[i] != to[i];
                    (sources[i], targets[i]) = counts ? (from[i], to[i]) : (-1, -1);
                }
            });
        }

        var starts = arrays.Rent<int>(rows + 1);
        var graph = new Graph(rows, starts, null, Lists.Make(new ByColumn(sources, targets), links, rows, starts, arrays.Rent<int>, workers, arrays), null);
        if (isDivided)
        {
            PeelAndTake(graph, sources, targets, links, group, workers, arrays);
            graph = Rest(graph, group, null, workers, arrays);
            for (var rounds = 0; graph.Links >= workers.Bounds.SplitLinks && rounds < MostRounds;) graph = Split(graph, group, ref rounds, workers, arrays);
        }

        arrays.Return(sources);
        arrays.Return(targets);
        Walk(graph, group, arrays);

        // So far a group has the name of any of its rows.
        var first = arrays.Rent<int>(rows);
        workers.For(rows, (_, start, end) => Array.Fill(first, int.MaxValue, start, end - start));
        workers.For(rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++)
            {
                ref var place = ref first[group[i]];
                for (var held = Volatile.Read(ref place); i < held && Interlocked.CompareExchange(ref place, i, held) is var now && now != held;) held = now;
            }
        });
        workers.For(rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++) group[i] = first[group[i]];
        });
        arrays.Return(first);
    }

    /// <summary>
    /// The same where each link leads both ways. Every row knows one before it that is in its group, or that it is the first. Each link has the first of
    /// one end come after that of the other, and whoever looks for the first of a row halves the way there (Tarjan and van Leeuwen, "Worst-case Analysis of Set
    /// Union Algorithms", 1984). No core waits for another. Where links are many for each row, some of them spread over all go first. After them most
    /// rows know the first of their group, so for most of the other links both ends know the same one, which one look at each end says (Sutton,
    /// Ben-Nun and Barak, "Optimizing Parallel Graph Connectivity Computation via Subgraph Sampling", 2018, who take some of each row's links).
    /// Where half of the links or more begin in one group by then, a bit for each row says whether it is in that. The bits of a million rows are in a
    /// core's own cache, what each row knows is not, and a link between two such rows is done with that.
    /// </summary>
    public static void Unite(int[] from, int[] to, int links, int[] group, int rows, Workers workers, Arrays? arrays = null)
    {
        long[]? large = null;
        workers.For(rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++) group[i] = i;
        });

        // One link in so many goes first, about two for each row.
        var apart = (long)links > (long)workers.Bounds.SampledLinks * rows ? Math.Max(links / Math.Max(2 * rows, 1), 2) : 1;
        if (workers.PartsOf(links) == 1)
        {
            for (var i = 0; apart > 1 && i < links; i += apart) JoinAlone(i);
            if (apart > 1)
            {
                for (var i = 0; i < rows; i++) group[i] = group[group[i]];
                large = Largest();
            }

            if (large is { } known)
            {
                var (ones, others, count) = (from, to, rows);
                for (var i = 0; i < links; i++)
                    if (!AreBoth(known, ones[i], others[i], count)) JoinAlone(i);
            }
            else
                for (var i = 0; i < links; i++) JoinAlone(i);

            // Whatever a row knows comes before it, so in their order one look is enough.
            for (var i = 0; i < rows; i++) group[i] = group[group[i]];
            if (large is not null) arrays?.Return(large);
            return;

            void JoinAlone(int i)
            {
                var (a, b) = (from[i], to[i]);
                if ((uint)a >= (uint)rows || (uint)b >= (uint)rows || group[a] == group[b]) return;
                while (group[a] != a) a = group[a] = group[group[a]];
                while (group[b] != b) b = group[b] = group[group[b]];
                if (a < b) group[b] = a;
                else group[a] = b;
            }
        }

        if (apart > 1)
        {
            workers.For((links - 1) / apart + 1, (_, start, end) =>
            {
                for (var i = start; i < end; i++) Join(i * apart);
            });
            Settle();
            large = Largest();
        }

        workers.For(links, (_, start, end) =>
        {
            if (large is not null)
            {
                // What the loop reads is its own, not that of whoever made it: then it stays in registers.
                var (known, ones, others, count) = (large, from, to, rows);
                for (var i = start; i < end; i++)
                    if (!AreBoth(known, ones[i], others[i], count)) Join(i);
            }
            else
                for (var i = start; i < end; i++) Join(i);
        });
        Settle();
        if (large is not null) arrays?.Return(large);

        // A row that is missing is in no group.
        static bool AreBoth(long[] known, int a, int b, int rows) => (uint)a < (uint)rows && (uint)b < (uint)rows && (known[a >> 6] >> a & known[b >> 6] >> b & 1) != 0;

        // A bit for each row of the group that most links of a sample begin in, or nothing if that is less than half of them. All rows know their first.
        // Rows without links say nothing: there may be as many as there are others.
        long[]? Largest()
        {
            const int Sampled = 1024;
            Span<int> firsts = stackalloc int[Sampled];
            for (var i = 0; i < Sampled; i++)
            {
                var mixed = (uint)i * 0x85EBCA6Bu;
                mixed = (mixed ^ (mixed >> 13)) * 0xC2B2AE35u;
                firsts[i] = from[(int)((ulong)(mixed ^ (mixed >> 16)) * (ulong)links >> 32)] is var row && (uint)row < (uint)rows ? group[row] : -1;
            }

            // In their order, one that at least half of them are is in the middle.
            firsts.Sort();
            var middle = firsts[Sampled / 2];
            if (middle < 0 || 2 * firsts.Count(middle) < Sampled) return null;
            var words = (rows + 63) / 64;
            var bits = arrays?.Rent<long>(words) ?? new long[words];
            workers.For(words, (_, start, end) =>
            {
                for (var w = start; w < end; w++)
                {
                    var word = 0L;
                    for (var i = w * 64; i < Math.Min(w * 64 + 64, rows); i++) word |= (group[i] == middle ? 1L : 0L) << i;
                    bits[w] = word;
                }
            });
            return bits;
        }

        void Join(int i)
        {
            var (a, b) = (from[i], to[i]);
            if ((uint)a >= (uint)rows || (uint)b >= (uint)rows || Volatile.Read(ref group[a]) == Volatile.Read(ref group[b])) return;
            while (true)
            {
                (a, b) = (First(a), First(b));
                if (a == b) break;
                var (low, high) = a < b ? (a, b) : (b, a);
                if (Interlocked.CompareExchange(ref group[high], low, high) == high) break;
            }
        }

        // Lets every row know the first of its group, while no links are joined.
        void Settle()
        {
            // At first every row comes near its first one, so that a long way is not gone again by every row behind it. After that no core changes a row of another, because
            // that may have found its first already.
            workers.For(rows, (_, start, end) =>
            {
                for (var i = start; i < end; i++) Volatile.Write(ref group[i], First(i));
            });
            workers.For(rows, (_, start, end) =>
            {
                for (var i = start; i < end; i++)
                {
                    var first = Volatile.Read(ref group[i]);
                    for (var before = Volatile.Read(ref group[first]); before != first; before = Volatile.Read(ref group[first])) first = before;
                    Volatile.Write(ref group[i], first);
                }
            });
        }

        int First(int row)
        {
            var before = Volatile.Read(ref group[row]);
            while (before != row)
            {
                var further = Volatile.Read(ref group[before]);
                if (further != before) Volatile.Write(ref group[row], further);
                (row, before) = (before, further);
            }

            return row;
        }
    }

    /// <summary>
    /// Where links are many for each row, most of them tend to be in one group. This takes out the group of a row with many links before there are
    /// lists, which take most of the time: it goes over all links, as they are, until the row leads to nothing more and nothing more leads to it.
    /// What has both marks is the group. No other group has links to it and from it, and none has rows with different marks, so few links are
    /// left, and only these are returned. Gives nothing if the ways are long or if the group of that row is a small one.
    /// </summary>
    static (int[] Sources, int[] Targets, int Links)? TakeByPasses(int[] from, int[] to, int links, int[] group, int rows, Workers workers, Arrays arrays)
    {
        const int Sampled = 1024, MostPasses = 6, FewOf = 8, MostAfter = 64;
        var sample = new int[Sampled];
        for (var i = 0; i < Sampled; i++)
        {
            var mixed = (uint)i * 0x85EBCA6Bu;
            mixed = (mixed ^ (mixed >> 13)) * 0xC2B2AE35u;
            sample[i] = (int)((ulong)(mixed ^ (mixed >> 16)) * (ulong)links >> 32);
        }

        // The row that most links of the sample begin at.
        int[] heads = [.. sample.Select(i => from[i]).Order()];
        var (row, longest) = (-1, 0);
        for (int i = 0, begin = 0; i < Sampled; i++)
        {
            if (heads[i] != heads[begin]) begin = i;
            if ((uint)heads[i] < (uint)rows && i - begin + 1 > longest) (row, longest) = (heads[i], i - begin + 1);
        }

        if (row < 0) return null;
        var words = (rows + 63) / 64;
        var (after, before) = (arrays.Rent<long>(words), arrays.Rent<long>(words));
        Array.Clear(after, 0, words);
        Array.Clear(before, 0, words);
        after[row >> 6] = before[row >> 6] = 1L << row;
        try
        {
            // The links whose further end has no mark, once these are few: from then on each core goes only over its own.
            List<int>[]? openAfter = null, openBefore = null;
            for (var pass = 0; openAfter is null || openBefore is null; pass++)
            {
                if (pass == MostPasses) return null;
                var parts = workers.PartsOf(links);
                var (found, keptAfter, keptBefore) = (new long[parts], openAfter is null && IsFew(after, to) ? new List<int>[parts] : null, openBefore is null && IsFew(before, from) ? new List<int>[parts] : null);
                var (goesAfter, goesBefore) = (openAfter is null, openBefore is null);
                workers.For(links, (part, start, end) =>
                {
                    var (sources, targets, ahead, behind, count) = (from, to, after, before, 0L);
                    var (leftAfter, leftBefore) = (keptAfter is null ? null : new List<int>(), keptBefore is null ? null : new List<int>());
                    for (var i = start; i < end; i++)
                    {
                        var (a, b) = (sources[i], targets[i]);
                        if ((uint)a >= (uint)rows || (uint)b >= (uint)rows) continue;
                        if (goesAfter && !Has(ahead, b))
                        {
                            if (Has(ahead, a)) count += Put(ahead, b);
                            else leftAfter?.Add(i);
                        }

                        if (goesBefore && !Has(behind, a))
                        {
                            if (Has(behind, b)) count += Put(behind, a);
                            else leftBefore?.Add(i);
                        }
                    }

                    found[part] = count;
                    if (keptAfter is not null) keptAfter[part] = leftAfter!;
                    if (keptBefore is not null) keptBefore[part] = leftBefore!;
                });
                openAfter ??= keptAfter;
                openBefore ??= keptBefore;

                // Nothing more is found while many links lead to rows without a mark: the row is not in the group that most are in.
                if ((openAfter is null || openBefore is null) && found.Sum() < rows / 64) return null;
            }

            if (!Finish(openAfter, from, to, after) || !Finish(openBefore, to, from, before)) return null;

            // From here on a bit of the one says whether a row is in the group.
            var taken = arrays.Rent<long>(words);
            for (var w = 0; w < words; w++) taken[w] = after[w] & before[w];
            workers.For(rows, (_, start, end) =>
            {
                for (var i = start; i < end; i++)
                    if (Has(taken, i)) group[i] = row;
            });

            // Only links between rows with the same marks can be inside of a group.
            var left = new List<int>[workers.PartsOf(links)];
            workers.For(links, (part, start, end) =>
            {
                var (sources, targets, gone, mine) = (from, to, taken, left[part] = []);
                for (var i = start; i < end; i++)
                {
                    var (a, b) = (sources[i], targets[i]);
                    if ((uint)a >= (uint)rows || (uint)b >= (uint)rows || Has(gone, a) || Has(gone, b)) continue;
                    if (a != b && Has(after, a) == Has(after, b) && Has(before, a) == Has(before, b)) mine.Add(i);
                }
            });
            arrays.Return(taken);
            var count = left.Sum(l => l.Count);
            var (restFrom, restTo, at) = (arrays.Rent<int>(count), arrays.Rent<int>(count), 0);
            foreach (var part in left)
                foreach (var i in part)
                    (restFrom[at], restTo[at++]) = (from[i], to[i]);
            return (restFrom, restTo, count);
        }
        finally
        {
            arrays.Return(after);
            arrays.Return(before);
        }

        static bool Has(long[] marks, int i) => (Volatile.Read(ref marks[i >> 6]) >> i & 1) != 0;

        static long Put(long[] marks, int i) => (Interlocked.Or(ref marks[i >> 6], 1L << i) >> i & 1) == 0 ? 1 : 0;

        // Whether of the links of the sample no more than one in so many lead to a row without a mark.
        bool IsFew(long[] marks, int[] tails) => FewOf * sample.Count(i => (uint)tails[i] < (uint)rows && !Has(marks, tails[i])) <= Sampled;

        // Goes on over the links that are left until nothing more is found, and says whether it came to that.
        bool Finish(List<int>[] open, int[] ones, int[] others, long[] marks)
        {
            for (var pass = 0; pass < MostAfter; pass++)
            {
                var found = new long[open.Length];
                workers.Each(open.Length, part =>
                {
                    var (mine, count, still) = (open[part], 0L, 0);
                    for (var k = 0; k < mine.Count; k++)
                    {
                        var i = mine[k];
                        if (Has(marks, others[i])) continue;
                        if (Has(marks, ones[i])) count += Put(marks, others[i]);
                        else mine[still++] = i;
                    }

                    mine.RemoveRange(still, mine.Count - still);
                    found[part] = count;
                });
                if (found.Sum() == 0) return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Takes off rows that nothing leads to or that lead nowhere, one after another. If many are left, takes out the group of the
    /// one with the most ways through it.
    /// </summary>
    static void PeelAndTake(Graph graph, int[] sources, int[] targets, int links, int[] group, Workers workers, Arrays arrays)
    {
        var (rows, firstOut, outs, firstIn) = (graph.Rows, graph.Starts, graph.To, arrays.Rent<int>(graph.Rows + 1));
        var ins = Lists.Make(new ByColumn(targets, sources), links, rows, firstIn, arrays.Rent<int>, workers, arrays);
        var (outLeft, inLeft) = (arrays.Rent<int>(rows), arrays.Rent<int>(rows));
        workers.For(rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++) (outLeft[i], inLeft[i]) = (firstOut[i + 1] - firstOut[i], firstIn[i + 1] - firstIn[i]);
        });
        workers.For(rows, (_, start, end) =>
        {
            var open = new Stack<int>();
            for (var i = start; i < end; i++)
            {
                if (firstOut[i + 1] == firstOut[i] || firstIn[i + 1] == firstIn[i]) Take(i);
                while (open.TryPop(out var row))
                {
                    for (var j = firstOut[row]; j < firstOut[row + 1]; j++)
                        if (Interlocked.Decrement(ref inLeft[outs[j]]) == 0)
                            Take(outs[j]);
                    for (var j = firstIn[row]; j < firstIn[row + 1]; j++)
                        if (Interlocked.Decrement(ref outLeft[ins[j]]) == 0)
                            Take(ins[j]);
                }
            }

            void Take(int row)
            {
                if (Volatile.Read(ref group[row]) < 0 && Interlocked.CompareExchange(ref group[row], row, -1) == -1) open.Push(row);
            }
        });

        // What is left of the counts are links between rows without a group.
        var (left, best) = (new long[workers.PartsOf(rows)], new (long Ways, int Row)[workers.PartsOf(rows)]);
        workers.For(rows, (part, start, end) =>
        {
            for (var i = start; i < end; i++)
            {
                if (group[i] >= 0) continue;
                left[part] += outLeft[i];
                if ((long)outLeft[i] * inLeft[i] is var ways && ways > best[part].Ways) best[part] = (ways, i);
            }
        });
        if (left.Sum() >= workers.Bounds.SplitLinks)
        {
            var row = best.MaxBy(b => b.Ways).Row;
            var (after, before) = (outLeft, inLeft);
            workers.For(rows, (_, start, end) =>
            {
                for (var i = start; i < end; i++) (after[i], before[i]) = (group[i] < 0 ? 0 : 1, 1);
            });
            Reach(row, rows, firstOut, outs, firstIn, ins, after, null, workers);
            workers.For(rows, (_, start, end) =>
            {
                for (var i = start; i < end; i++)
                    if (group[i] < 0 && after[i] != 0)
                        before[i] = 0;
            });
            Reach(row, rows, firstIn, ins, firstOut, outs, before, group, workers);
        }

        foreach (var array in new[] { firstIn, ins, outLeft, inLeft }) arrays.Return(array);
    }

    /// <summary>
    /// Marks all that a row leads to along links, except through rows that have a mark already. Each core goes on with what it
    /// finds, so long chains take few rounds. Where what waits has so many links that looking from the other end is less work,
    /// each row without a mark looks for one that leads to it and is reached, and stops at the first (Beamer, Asanovic and
    /// Patterson, "Direction-Optimizing Breadth-First Search", 2012).
    /// </summary>
    /// <param name="starts">Where the links that lead on from each row begin, in <paramref name="to"/>.</param>
    /// <param name="backStarts">The same for the links that lead to it, in <paramref name="back"/>.</param>
    /// <param name="marks">Not 0 where a row is not to be gone through. What is reached gets <see cref="Reached"/>.</param>
    /// <param name="named">What gets the row's name wherever a mark is made, if anything does.</param>
    static void Reach(int from, int rows, int[] starts, int[] to, int[] backStarts, int[] back, int[] marks, int[]? named, Workers workers)
    {
        marks[from] = Reached;
        if (named is not null) named[from] = from;
        int[] next = [from];
        var shares = workers with { Grain = AtOnce / 8 };
        var links = (long)starts[rows];
        for (var waves = 0; next.Length > 0; waves++)
        {
            // Looking from the other end is worth it when what waits has more than a part of all links, and until few rows are found.
            long waiting = 0;
            if (next.Length > rows / MostWaiting)
                foreach (var row in next) waiting += starts[row + 1] - starts[row];
            if (waiting > links / FewerFromBehind)
            {
                next = Behind(from, rows, backStarts, back, marks, named, workers);
                continue;
            }

            // Where the way is long and little waits at each step, cores wait for each other more than they work. Then they go on without rounds.
            if (waves >= MostWaves && workers.Count > 1)
            {
                Unhurried(from, rows, next, starts, to, marks, named, workers);
                return;
            }

            var (now, found) = (next, new List<int>[shares.PartsOf(next.Length)]);
            shares.For(now.Length, (part, start, end) =>
            {
                var open = found[part] = [];
                for (var i = start; i < end; i++) open.Add(now[i]);
                for (var steps = 0; open.Count > 0 && steps < AtOnce; steps++)
                {
                    var row = open[^1];
                    open.RemoveAt(open.Count - 1);
                    for (var j = starts[row]; j < starts[row + 1]; j++)
                    {
                        var target = to[j];
                        if (Volatile.Read(ref marks[target]) != 0 || Interlocked.CompareExchange(ref marks[target], Reached, 0) != 0) continue;
                        if (named is not null) named[target] = from;
                        open.Add(target);
                    }
                }
            });
            next = found is [var only] ? [.. only] : [.. found.SelectMany(f => f)];
        }
    }

    /// <summary>
    /// The rest of a reach without rounds: each core goes on with what it finds, and takes from another one when it has nothing left
    /// (<see cref="BestTogether"/>, with all rows at one level).
    /// </summary>
    static void Unhurried(int from, int rows, int[] next, int[] starts, int[] to, int[] marks, int[]? named, Workers workers)
    {
        var waiting = new List<long>[] { [.. next.Select(row => BestFirst.Entry(row, 0))] };
        var together = BestTogether.Of([[]], [rows], false, waiting, workers)!;
        workers.Each(workers.Count, i =>
        {
            var core = together.Join(i);
            try
            {
                while (core.Take(out _, out var row))
                    for (var j = starts[row]; j < starts[row + 1]; j++)
                    {
                        var target = to[j];
                        if (Volatile.Read(ref marks[target]) != 0 || Interlocked.CompareExchange(ref marks[target], Reached, 0) != 0) continue;
                        if (named is not null) named[target] = from;
                        core.Add(0, target, 0);
                    }
            }
            catch
            {
                together.Stop();
                throw;
            }
        });
    }

    /// <summary>
    /// Goes through all rows until only few more are reached, and returns those of the last time, from which there is more to reach.
    /// </summary>
    static int[] Behind(int from, int rows, int[] backStarts, int[] back, int[] marks, int[]? named, Workers workers)
    {
        while (true)
        {
            var found = new List<int>[workers.PartsOf(rows)];
            workers.For(rows, (part, start, end) =>
            {
                var here = found[part] = [];
                for (var row = start; row < end; row++)
                {
                    if (marks[row] != 0) continue;
                    for (var j = backStarts[row]; j < backStarts[row + 1]; j++)
                    {
                        if (Volatile.Read(ref marks[back[j]]) != Reached) continue;
                        Volatile.Write(ref marks[row], Reached);
                        if (named is not null) named[row] = from;
                        here.Add(row);
                        break;
                    }
                }
            });
            var count = found.Sum(f => f.Count);
            if (count <= rows / MostWaiting) return [.. found.SelectMany(f => f)];
        }
    }

    /// <summary>The rows without a group, and the links between them that may still join some.</summary>
    static Graph Rest(Graph graph, int[] group, Func<int, int, bool>? isKept, Workers workers, Arrays arrays)
    {
        var numbers = arrays.Rent<int>(graph.Rows);
        bool IsOpen(int row) => group[graph.NameOf(row)] < 0;
        bool IsLeft(int row, int link) => graph.To[link] is var to && IsOpen(to) && (isKept is null || isKept(row, to));
        var (rows, links) = (new long[workers.PartsOf(graph.Rows)], new long[workers.PartsOf(graph.Rows)]);
        workers.For(graph.Rows, (part, start, end) =>
        {
            var (open, left) = (0L, 0L);
            for (var i = start; i < end; i++)
            {
                if (!IsOpen(i)) continue;
                open++;
                for (var j = graph.Starts[i]; j < graph.Starts[i + 1]; j++) left += IsLeft(i, j) ? 1 : 0;
            }

            (rows[part], links[part]) = (open, left);
        });
        var (count, total) = ((int)Workers.Accumulate(rows), (int)Workers.Accumulate(links));
        workers.For(graph.Rows, (part, start, end) =>
        {
            var at = (int)rows[part];
            for (var i = start; i < end; i++) numbers[i] = IsOpen(i) ? at++ : -1;
        });
        var (starts, from, to, names) = (arrays.Rent<int>(count + 1), arrays.Rent<int>(total), arrays.Rent<int>(total), arrays.Rent<int>(count));
        starts[count] = total;
        workers.For(graph.Rows, (part, start, end) =>
        {
            var at = (int)links[part];
            for (var i = start; i < end; i++)
            {
                var row = numbers[i];
                if (row < 0) continue;
                (starts[row], names[row]) = (at, graph.NameOf(i));
                for (var j = graph.Starts[i]; j < graph.Starts[i + 1]; j++)
                    if (IsLeft(i, j))
                        (from[at], to[at++]) = (row, numbers[graph.To[j]]);
            }
        });
        Return(graph, arrays);
        arrays.Return(numbers);
        return new(count, starts, from, to, names);
    }

    static void Return(Graph graph, Arrays arrays)
    {
        foreach (var array in new[] { graph.Starts, graph.From, graph.To, graph.Names })
            if (array is not null)
                arrays.Return(array);
    }

    static Graph Split(Graph graph, int[] group, ref int rounds, Workers workers, Arrays arrays)
    {
        var (above, below) = (arrays.Rent<int>(graph.Rows), arrays.Rent<int>(graph.Rows));

        // Another order each time, so that no order of the rows is a bad one.
        var salt = (uint)(rounds * 2 + 1) * 0x9E3779B1u;
        workers.For(graph.Rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++) above[i] = below[i] = i;
        });
        for (var isChanged = true; isChanged; rounds++)
        {
            // What has been learned so far is not all there is to learn, so it says nothing.
            if (rounds >= MostRounds) return graph;
            var changes = 0;
            workers.For(graph.Links, (_, start, end) =>
            {
                var changed = false;
                for (var i = start; i < end; i++)
                {
                    var (a, b) = (graph.From![i], graph.To[i]);
                    changed |= Raise(ref above[b], above[a], salt) | Raise(ref below[a], below[b], salt);
                }

                if (changed) Volatile.Write(ref changes, 1);
            });
            workers.For(graph.Rows, (_, start, end) =>
            {
                var changed = false;
                for (var i = start; i < end; i++)
                {
                    changed |= Raise(ref above[i], Volatile.Read(ref above[Volatile.Read(ref above[i])]), salt);
                    changed |= Raise(ref below[i], Volatile.Read(ref below[Volatile.Read(ref below[i])]), salt);
                }

                if (changed) Volatile.Write(ref changes, 1);
            });
            isChanged = changes != 0;
        }

        workers.For(graph.Rows, (_, start, end) =>
        {
            for (var i = start; i < end; i++)
                if (above[i] == below[i])
                    group[graph.NameOf(i)] = graph.NameOf(above[i]);
        });
        var rest = Rest(graph, group, (a, b) => above[a] == above[b] && below[a] == below[b], workers, arrays);
        arrays.Return(above);
        arrays.Return(below);
        return rest;
    }

    /// <summary>Replaces a row by one that is higher in the order of this round.</summary>
    static bool Raise(ref int place, int row, uint salt)
    {
        while (true)
        {
            var held = Volatile.Read(ref place);
            if (held == row || Height(row, salt) <= Height(held, salt)) return false;
            if (Interlocked.CompareExchange(ref place, row, held) == held) return true;
        }
    }

    /// <summary>A number of its own for each row, in an order that looks random.</summary>
    static uint Height(int row, uint salt)
    {
        var mixed = ((uint)row ^ salt) * 0x85EBCA6Bu;
        return (mixed ^ (mixed >> 15)) * 0xC2B2AE35u;
    }

    /// <summary>Tarjan's walk.</summary>
    static void Walk(Graph graph, int[] group, Arrays arrays)
    {
        var (rows, starts, targets) = (graph.Rows, graph.Starts, graph.To);

        // When each row was met, counted from one, and the earliest open row it leads back to. That is zero once it has a group.
        var (next, met, back) = (arrays.Rent<int>(rows), arrays.Rent<int>(rows), arrays.Rent<int>(rows));
        starts.AsSpan(0, rows).CopyTo(next);
        Array.Clear(met, 0, rows);
        var (path, open) = (new Stack<int>(), new Stack<int>());
        var time = 0;
        for (var root = 0; root < rows; root++)
        {
            if (met[root] != 0 || group[graph.NameOf(root)] >= 0) continue;
            path.Push(root);
            while (path.TryPeek(out var row))
            {
                if (met[row] == 0)
                {
                    met[row] = back[row] = ++time;
                    open.Push(row);
                }

                var isDone = true;
                var (at, end, earliest) = (next[row], starts[row + 1], back[row]);
                for (; at < end; at++)
                {
                    var target = targets[at];
                    if (met[target] == 0)
                    {
                        path.Push(target);
                        isDone = false;
                        break;
                    }

                    if (back[target] != 0) earliest = Math.Min(earliest, back[target]);
                }

                (next[row], back[row]) = (at, earliest);
                if (!isDone) continue;
                path.Pop();
                if (earliest != met[row]) continue;
                int member;
                do (group[graph.NameOf(member = open.Pop())], back[member]) = (graph.NameOf(row), 0);
                while (member != row);
            }
        }

        foreach (var array in new[] { next, met, back }) arrays.Return(array);
        Return(graph, arrays);
    }
}
