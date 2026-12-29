using System.Numerics;
using Canopy.Cpu;
using Canopy.Parallel;
using Canopy.Scalar;

namespace Canopy.Reference;

/// <summary>
/// Every command, made of <see cref="Primitives"/> alone, and none of the CPU's commands. Kernels are the CPU's, which are given one row
/// at a time, and so is the host's part of a run: tables go in, commands run one after another, and row counts are numbers of the host.
/// </summary>
sealed class ReferenceRun(ParallelProgram program, Primitives all, RunOptions options) : CpuRun(program, new(1, int.MaxValue), options, new())
{
    protected override void Execute(Command command)
    {
        switch (command)
        {
            case Apply apply:
                for (var i = 0; i < apply.Writes.Length; i++) New(apply.Writes[i], Rows((long)Counts[apply.Rows] * apply.ScaleOf(i), 4));
                Each(apply.Kernel, Counts[apply.Rows], null);
                break;
            case Update update: Each(update.Kernel, Counts[update.Rows], _ => new("")); break;
            case Count count:
                Array.Clear(NewNarrow(count.Numbers, count.Results.Length));
                Each(count.Kernel, Counts[count.Rows], null);
                for (var i = 0; i < count.Results.Length; i++) Counts[count.Results[i]] = Columns.Narrow(count.Numbers)[i];
                break;
            case Keep keep: Store(keep.Index, keep.Kept, Kept(Counts[keep.Rows], Columns.Narrow(keep.Flags) is var flags ? i => flags[i] != 0 : null!)); break;
            case Unpack unpack:
            {
                var bits = Columns.Narrow(unpack.Bits);
                Store(unpack.Index, unpack.Kept, Kept(32 * Counts[unpack.Words], i => (bits[i >> 5] >>> i & 1) != 0));
                break;
            }

            case Expand expand: Execute(expand); break;
            case Sort sort: Store(sort.Order, -1, Sorted(Counts[sort.Rows], [.. sort.Words.Select((w, i) => WordOf(w, sort.TurnOfEach[i], sort.HalfOfEach[i]))])); break;
            case Divide divide:
            {
                var order = Order(divide.Order, Counts[divide.Rows]);
                Store(divide.Start, -1, Starts(order, [.. divide.Words.Select(Columns.Narrow)]));
                Counts[divide.Groups] = Columns.Narrow(divide.Start).Length - 1;
                break;
            }

            case Pick pick:
            {
                var (starts, order) = (Columns.Narrow(pick.Start), pick.Order < 0 ? null : Columns.Narrow(pick.Order));
                var result = NewNarrow(pick.Row, Counts[pick.Groups]);
                all.Apply(Counts[pick.Groups], i =>
                {
                    var place = pick.Last ? starts[i + 1] - 1 : starts[i];
                    result[i] = order is null ? place : order[place];
                });
                break;
            }

            case PickBest best:
            {
                // If the rows of each group are sorted by their words too, its best one is at one of its ends.
                var (starts, order) = (Columns.Narrow(best.Start), Order(best.Order, Counts[best.Rows]));
                var (begins, group) = (new int[order.Length], new int[order.Length]);
                all.Apply(Counts[best.Groups], i => begins[starts[i]] = 1);
                var before = all.RunningTotal(order.Length, i => begins[i]);
                all.Apply(order.Length, i => group[order[i]] = (int)before[i + 1]);
                var sorted = Sorted(order.Length, [group, .. best.Words.Select(Columns.Narrow)]);
                var result = NewNarrow(best.Row, Counts[best.Groups]);
                all.Apply(Counts[best.Groups], i => result[i] = sorted[best.Last ? starts[i + 1] - 1 : starts[i]]);
                break;
            }

            case GroupTotal total:
            {
                var (values, starts, order) = (Columns.Wide(total.Value), Columns.Narrow(total.Start), Order(total.Order, Counts[total.Rows]));
                var before = all.RunningTotal(Counts[total.Rows], i => values[order[i]]);
                var totals = NewWide(total.Total, Counts[total.Groups]);
                all.Apply(Counts[total.Groups], i => totals[i] = unchecked(before[starts[i + 1]] - before[starts[i]]));
                break;
            }

            case Parallel.RunningTotal running:
            {
                var amounts = Columns.Wide(running.Amount);
                var before = all.RunningTotal(Counts[running.Rows], i => amounts[i]);
                var result = NewWide(running.Before, Counts[running.Rows]);
                all.Apply(Counts[running.Rows], i => result[i] = before[i]);
                break;
            }

            case Take take:
            {
                var index = Columns.Narrow(take.Index);
                for (var c = 0; c < take.From.Length; c++)
                {
                    New(take.To[c], Counts[take.Rows]);
                    var copy = Copy(Columns[take.From[c]]!, Columns[take.To[c]]!);
                    all.Apply(Counts[take.Rows], i => copy(index[i], i));
                }

                break;
            }

            case Concat concat:
            {
                var before = all.RunningTotal(concat.Rows.Length, i => Counts[concat.Rows[i]]);
                Counts[concat.Total] = Rows(before[^1], 4);
                for (var c = 0; c < concat.To.Length; c++)
                {
                    New(concat.To[c], Counts[concat.Total]);
                    for (var part = 0; part < concat.Rows.Length; part++)
                    {
                        var (copy, first) = (Copy(Columns[concat.From[part][c]]!, Columns[concat.To[c]]!), (int)before[part]);
                        all.Apply(Counts[concat.Rows[part]], i => copy(i, first + i));
                    }
                }

                break;
            }

            case Scatter scatter: Execute(scatter); break;
            case Gather gather:
            {
                var (starts, members) = Lists(Columns.Narrow(gather.Key), Counts[gather.Rows], Math.Max(Counts[gather.Places], 1));
                Store(gather.Start, -1, starts);
                var values = gather.Value < 0 ? null : Columns.Narrow(gather.Value);
                var kept = NewNarrow(gather.Members, members.Length);
                all.Apply(members.Length, i => kept[i] = values is null ? members[i] : values[members[i]]);
                break;
            }

            case Lookup lookup:
            {
                var (rows, left) = (Counts[lookup.Rows], lookup.Left < 0 ? null : Columns.Narrow(lookup.Left));
                int[][] words = [.. lookup.Words.Select(Columns.Narrow)];
                // Every key is found by its hash, which kernels take as readily as a table of all keys.
                var (places, size) = (Math.Max(rows, 1), KeyIndex.IntsFor(words.Length));
                var index = Columns.Indexes[lookup.Start] = new KeyIndex(0, 0, 0, places, size);
                var keys = new int[rows];
                all.Apply(rows, i => keys[i] = left is not null && left[i] < 0 ? -1 : words.Length switch { 1 => index.Place(words[0][i]), 2 => index.Place(words[0][i], words[1][i]), _ => index.Place([.. words.Select(w => w[i])]) });
                var (starts, members) = Lists(keys, rows, places);
                Store(lookup.Start, -1, starts);
                if (lookup.Order is { } ordering)
                {
                    // Each list is put in the order of its keys, and then of the column.
                    var order = Columns.Narrow(ordering);
                    for (var place = 0; place < places; place++)
                    {
                        var sorted = members.Skip(starts[place]).Take(starts[place + 1] - starts[place]).OrderBy(row => words.Select(word => (uint)word[row]).ToArray(), Comparer<uint[]>.Create((one, other) => one.AsSpan().SequenceCompareTo(other))).ThenBy(row => (uint)order[row]).ToArray();
                        sorted.CopyTo(members, starts[place]);
                    }

                    var values = NewNarrow(lookup.Values!.Value, members.Length);
                    all.Apply(members.Length, i => values[i] = order[members[i]]);
                }

                var kept = NewNarrow(lookup.Members, size * members.Length);
                all.Apply(size * members.Length, i => kept[i] = i % size == size - 1 ? lookup.Beside < 0 ? members[i / size] : Columns.Narrow(lookup.Beside)[members[i / size]] : i % size < words.Length ? words[i % size][members[i / size]] : 0);
                break;
            }

            case Compose compose:
            {
                // Rows of one side for each row of the other, found by the hash of their keys, and all that meet one after another.
                var (fromRows, toRows) = (Counts[compose.FromRows], Counts[compose.ToRows]);
                int[][] fromWords = [.. compose.FromWords.Select(Columns.Narrow)], toWords = [.. compose.ToWords.Select(Columns.Narrow)];
                var places = Math.Max(toRows, 1);
                var index = new KeyIndex(0, 0, 0, places, KeyIndex.IntsFor(toWords.Length));
                int PlaceOf(int[][] words, int row) => index.PlaceOf(words.Aggregate(0u, (hash, word) => CpuColumns.Hash(hash, word[row])));
                var keys = new int[toRows];
                all.Apply(toRows, i => keys[i] = PlaceOf(toWords, i));
                var (starts, members) = Lists(keys, toRows, places);
                IEnumerable<int> Meeting(int row) =>
                    Enumerable.Range(starts[PlaceOf(fromWords, row)], starts[PlaceOf(fromWords, row) + 1] - starts[PlaceOf(fromWords, row)]).Select(at => members[at]).Where(other => fromWords.Zip(toWords).All(w => w.First[row] == w.Second[other]));
                var (from, to) = (Columns.Narrow(compose.From), Columns.Narrow(compose.To));
                // Numbers with a sign are moved up by half of all there are, so that their order is that of numbers without one.
                var (up, upLast) = (compose.IsFromSigned ? 1u << 31 : 0, compose.IsToSigned ? 1u << 31 : 0);
                var pairs = new SortedSet<(uint, uint)>(Enumerable.Range(0, fromRows).SelectMany(i => Meeting(i).Select(row => (unchecked((uint)from[i] + up), unchecked((uint)to[row] + upLast)))));
                var made = Counts[compose.Made] = Rows(pairs.Count, 8);
                var (one, other) = (NewNarrow(compose.Writes[0], made), NewNarrow(compose.Writes[1], made));
                foreach (var (at, (first, last)) in pairs.Index()) (one[at], other[at]) = unchecked(((int)(first - up), (int)(last - upLast)));
                if (compose.Writes.Length < 3) break;
                var totals = pairs.ToDictionary(p => p, _ => 0L);
                long Amount(int column, int row) => column < 0 ? 1 : Schedule.Columns[column] == 'w' ? Columns.Wide(column)[row] : Columns.Narrow(column)[row];
                for (var i = 0; i < fromRows; i++)
                    foreach (var row in Meeting(i))
                        totals[unchecked(((uint)from[i] + up, (uint)to[row] + upLast))] += compose.Each * Amount(compose.FromAmount, i) * Amount(compose.ToAmount, row);
                if (Schedule.Columns[compose.Writes[2]] == 'w')
                {
                    var wide = NewWide(compose.Writes[2], made);
                    foreach (var (at, pair) in pairs.Index()) wide[at] = totals[pair];
                }
                else
                {
                    var narrow = NewNarrow(compose.Writes[2], made);
                    foreach (var (at, pair) in pairs.Index()) narrow[at] = (int)totals[pair];
                }

                break;
            }

            case Chain chain: Execute(chain); break;
            case Merge merge:
                if (!Columns.Grown.TryGetValue(merge.Fact, out var table)) Columns.Grown.Add(merge.Fact, table = new ReferenceGrown(this, all));
                ((ReferenceGrown)table).Add(merge);
                break;
            case Cover cover: ((ReferenceGrown)Columns.Grown[cover.Fact]).Cover(); break;

            // Which facts are gone on with first never changes a result.
            case Prefer: break;
            case Collapse collapse: Execute(collapse); break;
            case Produce { Into: >= 0 } produce: Claim(produce, Counts[produce.Rows]); break;
            case Produce produce:
            {
                var made = Made(produce.Kernel, Counts[produce.Rows], _ => new(Kinds(produce.Writes)));
                Collect(made, produce.Made, produce.Writes);
                break;
            }

            case Along along: Execute(along); break;
            case Climb climb:
            {
                foreach (var column in climb.Writes) New(column, Counts[climb.Rows]);
                NewCleared(climb.Done, Counts[climb.Rows]);
                var made = Made(climb.Kernel, Counts[climb.Rows], _ => new(""));
                Counts[climb.Loops] = (int)all.Total(made.Length, i => made[i].Count);
                Made(climb.Kernel, Counts[climb.Rows], _ => new("") { IsLast = true });
                break;
            }

            case Rise rise:
            {
                var rows = Counts[rise.Rows];
                var (link, words) = (Columns.Narrow(rise.Link), NewNarrow(rise.Words, rows));
                foreach (var column in rise.Writes) New(column, rows);
                Made(rise.Kernel, rows, _ => new("") { IsFirst = true });

                // A word counts the children that are still to come above the bits of their state.
                all.Apply(rows, i =>
                {
                    if (link[i] >= 0) Interlocked.Add(ref words[link[i]], 1 << Rising.Bits);
                });
                Rises(rise.Kernel, rows, rise.Loops);
                Made(rise.Kernel, rows, _ => new("") { IsLast = true });
                break;
            }

            case Ascend ascend:
            {
                var rows = Counts[ascend.Rows];
                var (starts, waits) = (Columns.Narrow(ascend.Start), NewNarrow(ascend.Waits, rows));
                foreach (var column in ascend.Writes) New(column, rows);
                all.Apply(rows, i => waits[i] = starts[i + 1] - starts[i]);
                Rises(ascend.Kernel, rows, ascend.Loops);
                break;
            }

            case Walk walk: Execute(walk); break;
            case Mark mark:
            {
                var parts = new CpuSpread[Counts[mark.Rows]];
                Each(mark.Kernel, parts.Length, i => new("") { Spread = parts[i] = new() });
                if (mark.Swept >= 0)
                {
                    // The kernel of rows that may be gone over again says what is so by bits alone. Here it is run once, and all that it says goes on.
                    var bits = Columns.Narrow(mark.Swept);
                    var spread = new CpuSpread();
                    for (var i = 0; i < Counts[mark.SweptRows]; i++)
                        if ((bits[i >> 5] >> i & 1) != 0)
                            spread.Add([0, i]);
                    parts = [spread];
                    Counts[mark.Left] = 1;
                }

                Columns.Frontier = parts;
                break;
            }

            case Push { Searches: >= 0 } push: Search(push); break;
            case Push push: Execute(push); break;
            case WriteBytes write: Execute(write); break;

            // Row counts are the host's own numbers.
            case Quotient quotient: Counts[quotient.Result] = (int)(((long)Counts[quotient.Rows] + quotient.By - 1) / quotient.By); break;
            case Either either: Counts[either.Result] = Counts[either.Condition] == 0 == (either.IfNone == true) ? Counts[either.Rows] : 0; break;
            case Tally tally: Counts[tally.Total] = (int)Math.Min((long)Counts[tally.Total] + Counts[tally.Rows], int.MaxValue); break;
            case MustEqual equal:
                if (Counts[equal.Expected] != Counts[equal.Actual]) throw new RunStopped(RunStatus.Defect, equal.Problem);
                break;

            // Columns change their places, and nothing is gone over.
            case Carry carry: Execute(carry); break;
            case Loop loop: Execute(loop); break;
            case Break: break;

            // Rows of bits only find before the rounds what the rounds find. This finds nothing, which leaves all of it to them.
            case Close close:
                Counts[close.Closure[9]] = 0;
                New(close.Closure[10], 0);
                New(close.Closure[11], 0);
                break;

            case Settle settle: Execute(settle); break;
            default: throw new NotSupportedException($"The reference has no version of {command.GetType().Name}.");
        }
    }

    // What commands are made of.

    void Each(int kernel, int rows, Func<int, CpuRows>? made)
    {
        var run = Program.Cpu[kernel];
        all.Apply(rows, i => run(Columns, i, i + 1, made?.Invoke(i)!));
    }

    /// <summary>What each row makes.</summary>
    CpuRows[] Made(int kernel, int rows, Func<int, CpuRows> make)
    {
        var made = new CpuRows[rows];
        Each(kernel, rows, i => made[i] = make(i));
        return made;
    }

    void Rises(int kernel, int rows, int loops)
    {
        // Rows in a loop wait for each other, and are never solved.
        var made = Made(kernel, rows, _ => new(""));
        Counts[loops] = all.Total(rows, i => made[i].Count) == rows ? 0 : 1;
    }

    void Store(int column, int count, int[] values)
    {
        Charge(4L * values.Length);
        Columns[column] = values;
        if (count >= 0) Counts[count] = values.Length;
    }

    static Action<int, int> Copy(Array from, Array to) => from is long[] wide ? (i, j) => ((long[])to)[j] = wide[i] : (i, j) => ((int[])to)[j] = ((int[])from)[i];

    /// <summary>An order that a command was given, or that of the rows themselves.</summary>
    int[] Order(int column, int rows)
    {
        if (column >= 0) return Columns.Narrow(column)[..rows];
        var order = new int[rows];
        all.Apply(rows, i => order[i] = i);
        return order;
    }

    /// <summary>The rows with a flag, in order: a total of the flags before each says where it goes.</summary>
    internal int[] Kept(int rows, Func<int, bool> flag)
    {
        var before = all.RunningTotal(rows, i => flag(i) ? 1 : 0);
        var kept = new int[Rows(before[rows], 4)];
        all.Apply(rows, i =>
        {
            if (before[i + 1] != before[i]) kept[before[i]] = i;
        });
        return kept;
    }

    int[] WordOf(int column, int turn, int half) =>
        half == 0 ? Array.ConvertAll(Columns.Narrow(column), v => v ^ turn) : Array.ConvertAll(Columns.Wide(column), v => (int)(half == 1 ? v : v >> 32) ^ turn);

    /// <summary>Sorts one bit at a time, from the last to the first. Those without the bit come first, and equal rows stay in order.</summary>
    internal int[] Sorted(int rows, IReadOnlyList<int[]> words)
    {
        var order = Order(-1, rows);
        for (var w = words.Count - 1; w >= 0; w--)
            for (var bit = 0; bit < 32; bit++)
            {
                var (word, by, source) = (words[w], bit, order);
                var ones = all.Total(rows, i => word[i] >>> by & 1);
                if (ones == 0 || ones == rows) continue;
                var before = all.RunningTotal(rows, i => word[source[i]] >>> by & 1);
                var next = new int[rows];
                all.Apply(rows, i => next[(word[source[i]] >>> by & 1) == 0 ? i - before[i] : rows - ones + before[i]] = source[i]);
                order = next;
            }

        return order;
    }

    /// <summary>Where groups of rows with equal words begin in an order, and the number of rows after the last.</summary>
    internal int[] Starts(int[] order, IReadOnlyList<int[]> words)
    {
        var begins = Kept(order.Length, i => i == 0 || words.Any(w => w[order[i]] != w[order[i - 1]]));
        return [.. begins, order.Length];
    }

    /// <summary>The rows of each place, in order, and where they begin. Rows whose key is not a place are left out.</summary>
    (int[] Starts, int[] Members) Lists(int[] keys, int rows, int places)
    {
        var inside = Kept(rows, i => (uint)keys[i] < (uint)places);
        var own = new int[inside.Length];
        all.Apply(own.Length, i => own[i] = keys[inside[i]]);
        var order = Sorted(own.Length, [own]);
        var members = new int[own.Length];
        all.Apply(own.Length, i => members[i] = inside[order[i]]);

        // Each group says how many there are at its place, and a total of those says where each place begins.
        var groups = Starts(order, [own]);
        var sizes = new int[places];
        all.Apply(groups.Length - 1, g => sizes[own[order[groups[g]]]] = groups[g + 1] - groups[g]);
        var before = all.RunningTotal(places, i => sizes[i]);
        var starts = new int[places + 1];
        all.Apply(places + 1, i => starts[i] = (int)before[i]);
        return (starts, members);
    }

    void Collect(CpuRows[] made, int count, int[] writes)
    {
        var before = all.RunningTotal(made.Length, i => made[i].Count);
        Counts[count] = Rows(before[made.Length], 4);
        for (var c = 0; c < writes.Length; c++)
        {
            var at = c;
            New(writes[c], Counts[count]);
            all.Apply(made.Length, i => Array.Copy(made[i].Columns[at], 0, Columns[writes[at]]!, before[i], made[i].Count));
        }
    }

    // Commands.

    void Execute(Carry carry)
    {
        for (var i = 0; i < carry.From.Length; i++)
        {
            Release(carry.To[i]);
            (Columns[carry.To[i]], Columns[carry.From[i]]) = (Columns[carry.From[i]], null);
        }

        for (var i = 0; i < carry.CountsFrom.Length; i++) Counts[carry.CountsTo[i]] = Counts[carry.CountsFrom[i]];
    }

    /// <summary>Every command of every round, however few rows it has.</summary>
    void Execute(Loop loop)
    {
        var ends = new Liveness(loop, loop.Body);
        for (var i = 0; loop.Limit == 0 || i < loop.Limit; i++)
            if (!Execute(loop.Body, ends))
                break;
        foreach (var column in loop.Own) Release(column);
        Columns.Grown.Clear();
        Columns.Choice = null;
        Columns.Chained.Clear();
    }

    /// <summary>
    /// The finished table of facts that are each about a row. Sorting by that row puts what was given of one fact together, and the
    /// value that decides comes last if values are sorted too.
    /// </summary>
    void Execute(Settle settle)
    {
        var (rows, places) = (Counts[settle.Rows], Counts[settle.KeyRows]);
        var keys = Columns.Narrow(settle.From[0]);

        // Words whose unsigned order is that of the values, the most first.
        var values = new List<int[]>();
        foreach (var column in settle.Words)
        {
            var turned = settle.Combine == GrownCombine.Largest ? -1L : 0L;
            if (Columns[column] is long[] wide)
            {
                var (high, low) = (new int[rows], new int[rows]);
                all.Apply(rows, i => (high[i], low[i]) = ((int)((wide[i] ^ turned) >> 32) ^ int.MinValue, (int)(wide[i] ^ turned)));
                values.AddRange([high, low]);
                continue;
            }

            var (narrow, word) = (Columns.Narrow(column), new int[rows]);
            all.Apply(rows, i => word[i] = narrow[i] ^ (int)turned);
            values.Add(word);
        }

        // Without Largest the smallest comes first, and turned around so does the largest.
        var order = Sorted(rows, [keys, .. values]);
        var starts = Starts(order, [keys]);
        var made = Counts[settle.Made] = starts.Length - 1;
        if (settle.Combine == GrownCombine.Only && all.Total(made, g => values.Any(v => v[order[starts[g]]] != v[order[starts[g + 1] - 1]]) ? 1 : 0) > 0)
            throw new RunStopped(RunStatus.Defect, settle.Problem);
        for (var c = 0; c < settle.To.Length; c++)
        {
            New(settle.To[c], made);
            var copy = Copy(Columns[settle.From[c]]!, Columns[settle.To[c]]!);
            all.Apply(made, g => copy(order[starts[g]], g));
        }

        if (settle.Index < 0) return;
        var index = NewNarrow(settle.Index, places);
        all.Apply(places, i => index[i] = -1);
        all.Apply(made, g => index[keys[order[starts[g]]]] = g);
    }

    void Execute(Expand expand)
    {
        var (starts, sizes, rows) = (Columns.Narrow(expand.Start), Columns.Narrow(expand.Count), Counts[expand.Rows]);
        var before = all.RunningTotal(rows, i => sizes[i]);
        Counts[expand.Expanded] = Rows(before[rows], 8);
        var (owners, members) = (NewNarrow(expand.Owner, Counts[expand.Expanded]), NewNarrow(expand.Row, Counts[expand.Expanded]));
        all.Apply(Counts[expand.Expanded], i =>
        {
            // The last row that begins at or before this place.
            var (low, high) = (0, rows - 1);
            while (low < high)
            {
                var middle = (low + high + 1) / 2;
                if (before[middle] <= i) low = middle;
                else high = middle - 1;
            }

            (owners[i], members[i]) = (low, starts[low] + (int)(i - before[low]));
        });
    }

    void Execute(Scatter scatter)
    {
        var isWide = Schedule.Columns[scatter.Result] == 'w';
        if (scatter.IsWhole == true) New(scatter.Result, Counts[scatter.Places]);
        if (scatter.Rest is { } rest)
        {
            New(scatter.Result, Counts[scatter.Places]);
            var result = Columns[scatter.Result]!;
            all.Apply(Counts[scatter.Places], i =>
            {
                if (isWide) ((long[])result)[i] = rest;
                else ((int[])result)[i] = rest;
            });
        }

        var at = scatter.At < 0 ? null : Columns.Narrow(scatter.At);
        var copy = scatter.Value < 0 ? (i, j) => Columns.Narrow(scatter.Result)[j] = i : Copy(Columns[scatter.Value]!, Columns[scatter.Result]!);
        all.Apply(Counts[scatter.Rows], i => copy(i, at is null ? i : at[i]));
    }

    /// <summary>Rows are made findable anew each time, by sorting them by the list they belong to.</summary>
    void Execute(Chain chain)
    {
        var rows = Counts[chain.Rows];
        var lists = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(2 * rows, 16));
        foreach (var column in chain.Words.Append(chain.Heads).Append(chain.Next)) Release(column);
        foreach (var word in chain.Words) New(word, rows);
        var next = NewNarrow(chain.Next, rows);

        // Kernels take the number of lists from the length of the column.
        var heads = new int[lists];
        Store(chain.Heads, -1, heads);
        Each(chain.Kernel, rows, null);
        int[][] words = [.. chain.Words.Select(Columns.Narrow)];
        var slots = new int[rows];
        all.Apply(rows, i => slots[i] = CpuColumns.Slot(words.Aggregate(0u, (hash, word) => CpuColumns.Hash(hash, word[i])), lists));
        var order = Sorted(rows, [slots]);
        all.Apply(lists, i => heads[i] = -1);
        all.Apply(rows, i =>
        {
            next[order[i]] = i + 1 < rows && slots[order[i + 1]] == slots[order[i]] ? order[i + 1] : -1;
            if (i == 0 || slots[order[i - 1]] != slots[order[i]]) heads[slots[order[i]]] = order[i];
        });
    }

    /// <summary>Marks reach twice as far in each round. Whoever is on a chain that never ends leads into a loop.</summary>
    void Execute(Walk walk)
    {
        var rows = Counts[walk.Rows];
        var (from, link, marks) = (Columns.Narrow(walk.From), Columns.Narrow(walk.Link), NewNarrow(walk.Marks, rows));
        var far = new int[rows];
        all.Apply(rows, i => (marks[i], far[i]) = (from[i] != 0 ? 1 : 0, link[i]));
        for (var steps = 1L; steps <= 2L * rows; steps *= 2)
        {
            var (leads, before) = (far, marks[..rows]);
            all.Apply(rows, i =>
            {
                if (before[i] != 0 && leads[i] >= 0) marks[leads[i]] = 1;
            });
            var next = new int[rows];
            all.Apply(rows, i => next[i] = leads[i] < 0 ? -1 : leads[leads[i]]);
            far = next;
        }

        Counts[walk.Loops] = all.Total(rows, i => marks[i] != 0 && far[i] >= 0 ? 1 : 0) > 0 ? 1 : 0;
    }

    /// <summary>
    /// Each row is a map from every state that could be carried to it. Maps of rows that follow each other are combined, twice as
    /// many in each round, until each row knows what is carried from the first one to it.
    /// </summary>
    void Execute(Along along)
    {
        var rows = Counts[along.Rows];
        var (states, size, totals) = (along.States, along.States[0].Length, along.Totals);
        var carried = new long[rows][];
        if (along.Measure < 0 || rows == 0)
        {
            all.Apply(rows, i => carried[i] = new long[size + totals]);
        }
        else
        {
            var measure = Program.Cpu[along.Measure];

            // The first row begins with the start itself, whatever it is given.
            long[] After(int row, long[] state)
            {
                long[] result = [.. state, .. new long[totals]];
                measure(Columns, row, row + 1, new("") { Carried = result });
                return result;
            }

            int NumberOf(long[] what) => Array.FindIndex(states, s => s.AsSpan().SequenceEqual(what.AsSpan(0, size)));

            var first = After(0, new long[size]);
            var maps = new long[rows][][];
            all.Apply(rows, i => maps[i] = i == 0 ? [first] : [.. states.Select(s => After(i, s))]);
            for (var far = 1; far < rows; far *= 2)
            {
                var (before, distance) = (maps, far);
                var next = new long[rows][][];
                all.Apply(rows, i => next[i] = i < distance ? before[i] : [.. before[i - distance].Select(m => Together(m, before[i]))]);
                maps = next;
            }

            // Everything begins in the first row, so from there on each map has one entry.
            all.Apply(rows, i => carried[i] = i == 0 ? new long[size + totals] : [.. maps[i - 1][0]]);

            long[] Together(long[] one, long[][] then)
            {
                long[] result = [.. then[NumberOf(one)]];
                for (var t = size; t < result.Length; t++) result[t] = unchecked(result[t] + one[t]);
                return result;
            }
        }

        // What a table finds on a processor is here what the maps say, put into the column that the kernel reads it from.
        if (along.Class >= 0)
        {
            // The kernel says what the first row is given when it is given no rows.
            if (rows > 0) Program.Cpu[along.Measure](Columns, 0, 0, new("") { Carried = carried[0] });
            Columns[along.Before] = Array.ConvertAll(carried, c => (byte)c[0]);
            if (along.After >= 0)
            {
                var after = new byte[rows];
                all.Apply(rows, i =>
                {
                    long[] one = [.. carried[i]];
                    Program.Cpu[along.Measure](Columns, i, i + 1, new("") { Carried = one });
                    after[i] = (byte)one[0];
                });
                Columns[along.After] = after;
            }
        }

        foreach (var result in along.Results.Where(r => r.Every >= 0))
        {
            Counts[result.Rows] = Counts[result.Every];
            foreach (var column in result.Columns) New(column, Counts[result.Every]);
            if (result.IsNumbered) all.Apply(Counts[result.Every], row => Columns.Narrow(result.Columns[0])[row] = row);
        }

        var made = Made(along.Kernel, rows, i => new("")
        {
            Carried = carried[i],
            Results = [.. along.Results.Select(r => r.Bytes < 0 && r.Every < 0 ? new CpuRows(Kinds(r.Columns)) : null!)],
            Written = [.. along.Results.Select(r => r.Bytes < 0 ? null! : new CpuBytes())],
        });
        for (var i = 0; i < along.Results.Length; i++)
        {
            var (result, at) = (along.Results[i], i);
            if (result.Every >= 0) continue;
            if (result.Bytes < 0)
            {
                Collect([.. made.Select(m => m.Results[at])], result.Rows, result.Columns);
                continue;
            }

            var before = all.RunningTotal(rows, r => made[r].Written[at].Count);
            var output = new byte[Counts[result.Rows] = Rows(before[rows], 1)];
            Charge(output.Length);
            Columns[result.Bytes] = output;
            all.Apply(rows, r => made[r].Written[at].Written.CopyTo(output.AsSpan((int)before[r])));
        }
    }

    /// <summary>Everything that is new goes on by one step, and what that finds is new in the next round.</summary>
    void Execute(Push push)
    {
        var kernel = Program.Cpu[push.Kernel];
        var hasValues = push.Spreads.Any(s => s.Words >= 0);
        var found = Columns.Frontier;
        while (true)
        {
            var parts = found;
            var before = all.RunningTotal(parts.Count, i => SizeOf(parts[i]));
            var next = new int[2 * before[parts.Count]];
            all.Apply(parts.Count, i =>
            {
                var place = 2 * (int)before[i];
                parts[i].Waiting.CopyTo(next.AsSpan(place));
                place += 2 * parts[i].Count;
                for (var f = 0; f < parts[i].Found.Length; f++)
                    foreach (var entry in parts[i].Found[f])
                        (next[place++], next[place++]) = (f, BestFirst.PlaceOf(entry));
            });
            if (next.Length == 0) break;
            Counts[push.Rounds]++;
            var made = new CpuSpread[next.Length / 2];
            all.Apply(made.Length, i =>
            {
                made[i] = hasValues
                    ? new() { Left = int.MaxValue, Given = new(next, 2 * i, 2), Found = [.. push.Spreads.Select(_ => new List<long>())] }
                    : new() { Left = 1 };
                if (!hasValues) made[i].Add(next.AsSpan(2 * i, 2));
                kernel(Columns, 0, 0, new("") { Spread = made[i] });
            });
            found = made;
        }

        Columns.Frontier = [];

        static long SizeOf(CpuSpread part) => part.Count + part.Found.Sum(f => (long)f.Count);
    }

    /// <summary>
    /// The searches from many starts: for each parameter what it begins with spreads as if it were the only one, and its rows come after those of the
    /// parameters before it.
    /// </summary>
    void Search(Push push)
    {
        var fact = push.Spreads[0];
        var (rows, bits) = (Counts[fact.Rows], Columns.Narrow(fact.Known));
        var values = fact.Words < 0 ? null : Columns.Narrow(fact.Words);
        var starts = Columns.Frontier.SelectMany(p => p.Starts).ToLookup(s => (int)(s.Key >> 32));
        var parameters = starts.Select(s => s.Key).Order().ToArray();
        var hits = new (int[] Rows, int[] Words)[parameters.Length];
        all.Apply(parameters.Length, i =>
        {
            var spread = new CpuSpread { Left = int.MaxValue };
            foreach (var (key, word) in starts[parameters[i]])
            {
                if (values is null) spread.Reach(bits, rows, 0, (int)key);
                else if (fact.IsSmallest) spread.Lower(bits, rows, 0, (int)key, values, word);
                else spread.Raise(bits, rows, 0, (int)key, values, word);
            }

            Columns.Frontier = [spread];
            Execute(push with { Searches = -1 });
            int[] found = [.. Enumerable.Range(0, rows).Where(row => (bits[row >> 5] >> row & 1) != 0)];
            hits[i] = (found, values is null ? [] : [.. found.Select(row => values[row])]);

            // The next one finds nothing there.
            all.Apply(bits.Length, word => bits[word] = 0);
            if (values is not null) all.Apply(rows, row => values[row] = fact.IsSmallest ? -1 : 0);
        });

        Columns.Frontier = [];
        var before = all.RunningTotal(hits.Length, i => hits[i].Rows.Length);
        var total = Counts[push.Found] = checked((int)before[hits.Length]);
        var (parameterOf, rowOf) = (NewNarrow(push.Parameters, total), NewNarrow(push.Rows, total));
        var valueOf = push.Values < 0 ? null : NewNarrow(push.Values, total);
        all.Apply(hits.Length, i =>
        {
            all.Apply(hits[i].Rows.Length, j =>
            {
                var place = (int)before[i] + j;
                (parameterOf[place], rowOf[place]) = (parameters[i], hits[i].Rows[j]);
                if (valueOf is not null) valueOf[place] = hits[i].Words[j];
            });
        });
    }

    /// <summary>
    /// Each row learns the last row that leads to it and the last one it leads to. If both are the same, it is in that one's group.
    /// The others begin again without the links between rows that learned different things.
    /// </summary>
    void Execute(Collapse collapse)
    {
        var (rows, from, to, all_) = (Counts[collapse.Rows], Columns.Narrow(collapse.From), Columns.Narrow(collapse.To), Counts[collapse.Links]);
        if (collapse.IsEitherWay) (from, to, all_) = ([.. from[..all_], .. to[..all_]], [.. to[..all_], .. from[..all_]], 2 * all_);
        var last = new int[rows];
        all.Apply(rows, i => last[i] = -1);
        var links = Kept(all_, i => (uint)from[i] < (uint)rows && (uint)to[i] < (uint)rows && from[i] != to[i]);
        while (all.Total(rows, i => last[i] < 0 ? 1 : 0) > 0)
        {
            var above = Learned(to, from);
            var below = Learned(from, to);
            all.Apply(rows, i =>
            {
                if (last[i] < 0 && above[i] == below[i]) last[i] = above[i];
            });
            var held = links;
            var stay = Kept(held.Length, i => from[held[i]] is var a && to[held[i]] is var b && last[a] < 0 && last[b] < 0 && above[a] == above[b] && below[a] == below[b]);
            links = [.. stay.Select(i => held[i])];
        }

        // A group is named after its first row.
        var order = Sorted(rows, [last]);
        var starts = Starts(order, [last]);
        var first = new int[rows];
        all.Apply(starts.Length - 1, g => first[last[order[starts[g]]]] = order[starts[g]]);
        var group = NewNarrow(collapse.Group, rows);
        all.Apply(rows, i => group[i] = first[last[i]]);

        int[] Learned(int[] of, int[] by)
        {
            var (ends, others) = (new int[links.Length], new int[links.Length]);
            all.Apply(links.Length, i => (ends[i], others[i]) = (of[links[i]], by[links[i]]));
            var (begins, members) = Lists(ends, ends.Length, Math.Max(rows, 1));
            var best = new int[rows];
            all.Apply(rows, i => best[i] = i);
            for (var changes = 1L; changes > 0;)
            {
                var (before, next) = (best, new int[rows]);
                all.Apply(rows, i =>
                {
                    // What leads to a row that leads here leads here.
                    var most = before[before[i]];
                    for (var k = begins[i]; k < begins[i + 1]; k++) most = Math.Max(most, before[others[members[k]]]);
                    next[i] = Math.Max(before[i], most);
                });
                changes = all.Total(rows, i => next[i] != before[i] ? 1 : 0);
                best = next;
            }

            return best;
        }
    }

    void Execute(WriteBytes write)
    {
        var pieces = Counts[write.Rows] * write.Pieces;
        var (lengths, first, second, third) = (Columns.Narrow(write.Length), Columns.Narrow(write.First), Columns.Narrow(write.Second), Columns.Narrow(write.Third));
        var input = write.Input < 0 ? [] : Columns.Bytes(write.Input);
        var before = all.RunningTotal(pieces, i => lengths[i]);
        var output = new byte[Counts[write.Size] = Rows(before[pieces], 1)];
        Charge(output.Length);
        Columns[write.Output] = output;
        all.Apply(pieces, i =>
        {
            for (var b = 0; b < lengths[i]; b++)
                output[before[i] + b] = (uint)third[i] == WriteBytes.IsRange ? input[first[i] + b] : (byte)((b < 4 ? first[i] : b < 8 ? second[i] : third[i]) >>> (8 * (b & 3)));
        });
    }

    /// <summary>
    /// The table of a growing fact. Sorting puts candidates next to what is known of the same fact, and the first row of each group
    /// decides. What finds a fact later is the sorted order itself.
    /// </summary>
    // Rows that a table takes as they are made wait here for the next merge, which looks at them like at all others.
    void Claim(Produce produce, int rows)
    {
        var made = Made(produce.Kernel, rows, _ => new(Kinds(produce.Writes)));
        Collect(made, produce.Made, produce.Writes);
        var columns = produce.Writes.Select(c => (Array)Columns[c]!.Clone()).ToArray();
        ((ReferenceGrown)Columns.Grown[produce.Into]).Wait(columns, Counts[produce.Made], Program.Cpu[produce.Words]);
    }

    sealed class ReferenceGrown(ReferenceRun run, Primitives all) : GrownTable
    {
        Merge merge = null!, first = null!;
        readonly List<(Array[] Columns, int Rows)> waiting = [];
        CpuKernel wordsOfWaiting = null!;
        int[][] words = [];
        int[] index = [];

        CpuColumns Columns => run.Columns;

        int[] Counts => run.Counts;

        int Identity => merge.Combine == GrownCombine.Union ? merge.KeyWords + merge.ValueWords : merge.KeyWords;

        public void Cover()
        {
            if (merge.KeyRows < 0) return;
            foreach (var (column, value) in new[] { (merge.Index, -1), (merge.First, -1), (merge.Count, 0) })
            {
                if (column < 0) continue;
                var before = Columns[column]?.Length ?? 0;
                var rows = Math.Max(Counts[merge.KeyRows], 1);
                if (before >= rows) continue;
                Longer(column, before, rows);
                var longer = Columns.Narrow(column);
                all.Apply(rows - before, i => longer[before + i] = value);
            }
        }

        /// <summary>Gives a column more rows.</summary>
        void Longer(int column, int before, int after)
        {
            Array longer = run.Schedule.Columns[column] == 'w' ? new long[after] : new int[after];
            if (Columns[column] is { } held)
            {
                var copy = Copy(held, longer);
                all.Apply(before, i => copy(i, i));
                run.Release(column);
            }

            run.Charge(SizeOf(longer));
            Columns[column] = longer;
        }

        public void Wait(Array[] columns, int rows, CpuKernel words)
        {
            waiting.Add((columns, rows));
            wordsOfWaiting = words;
        }

        /// <summary>Puts the rows that wait after the candidates of a merge, with their words.</summary>
        /// <returns>How many candidates there are then.</returns>
        int TakeWaiting(int candidates)
        {
            var rows = candidates + waiting.Sum(one => one.Rows);
            var from = merge.From.Select((c, i) => Longest(c, waiting[0].Columns[i], i)).ToArray();
            var words = merge.Words.Select(c => Array.IndexOf(merge.From, c) is >= 0 and var same ? (int[])from[same] : new int[rows]).ToArray();
            var at = candidates;
            for (var w = 0; w < words.Length; w++)
                if (Array.IndexOf(merge.From, merge.Words[w]) < 0 && candidates > 0)
                    Array.Copy(Columns.Narrow(merge.Words[w]), words[w], candidates);
            foreach (var (block, more) in waiting)
            {
                var view = new CpuColumns(Columns.Length, Counts);
                for (var i = 0; i < first.From.Length; i++) view[first.From[i]] = block[i];
                var made = first.Words.Select(c => Array.IndexOf(first.From, c) is >= 0 and var same ? (int[])block[same] : new int[more]).ToArray();
                for (var w = 0; w < made.Length; w++) view[first.Words[w]] = made[w];
                if (more > 0 && first.Words.Any(c => Array.IndexOf(first.From, c) < 0)) wordsOfWaiting(view, 0, more, null!);
                for (var w = 0; w < made.Length; w++) Array.Copy(made[w], 0, words[w], at, more);
                at += more;
            }

            for (var i = 0; i < from.Length; i++) Columns[merge.From[i]] = from[i];
            for (var w = 0; w < words.Length; w++) Columns[merge.Words[w]] = words[w];
            waiting.Clear();
            return rows;

            // A column of the candidates, with what waits after them.
            Array Longest(int column, Array like, int i)
            {
                Array longer = like is long[] ? new long[rows] : new int[rows];
                if (candidates > 0) Array.Copy(Columns[column]!, longer, candidates);
                var at = candidates;
                foreach (var (block, more) in waiting)
                {
                    Array.Copy(block[i], 0, longer, at, more);
                    at += more;
                }

                return longer;
            }
        }

        public void Add(Merge now)
        {
            merge = now;
            first ??= now;
            var (candidates, before) = (Counts[merge.Rows], Counts[merge.KnownRows]);
            if (waiting.Count > 0) candidates = TakeWaiting(candidates);
            int[][] given = [.. merge.Words.Select(Columns.Narrow)];
            var keys = merge.KeyRows >= 0 ? Columns.Narrow(merge.From[0]) : [];
            if (merge.Nesting > 0 && Columns.Narrow(merge.From[^1]) is var depths && all.Total(candidates, i => depths[i] > merge.Nesting ? 1 : 0) > 0)
                throw new RunStopped(RunStatus.Defect, merge.TooDeep);
            Cover();

            // Nothing can be added to a set that is unknown.
            var sizes = merge.Combine == GrownCombine.Union && merge.KeyRows >= 0 && merge.Limit > 0 ? Columns.Narrow(merge.Count) : null;
            var used = run.Kept(candidates, i => sizes is null || sizes[keys[i]] >= 0);

            // What is known and then the candidates, as one table. Sorting leaves what is known first among equals.
            var rows = before + used.Length;
            var together = new int[given.Length][];
            for (var w = 0; w < given.Length; w++)
            {
                var (word, known, other) = (together[w] = new int[rows], words.Length > 0 ? words[w] : [], given[w]);
                all.Apply(rows, i => word[i] = i < before ? known[i] : other[used[i - before]]);
            }

            int[][] identity = together[..Identity];
            var order = run.Sorted(rows, identity);
            var starts = run.Starts(order, identity);
            var groups = starts.Length - 1;

            // The best value of each group comes first if values are sorted too, the largest of them turned around.
            var best = order;
            if (merge.Combine != GrownCombine.Union && merge.ValueWords > 0)
            {
                int[][] values = [.. together[merge.KeyWords..].Select(word =>
                {
                    var turned = new int[rows];
                    all.Apply(rows, i => turned[i] = merge.Combine == GrownCombine.Largest ? ~word[i] : word[i]);
                    return turned;
                })];
                best = run.Sorted(rows, [.. identity, .. values]);
                if (merge.Combine == GrownCombine.Only && all.Total(groups, g => values.Any(v => v[best[starts[g]]] != v[best[starts[g + 1] - 1]]) ? 1 : 0) > 0)
                    throw new RunStopped(RunStatus.Defect, merge.Problem);
            }

            var added = run.Kept(groups, g => order[starts[g]] >= before);
            var better = run.Kept(groups, g => order[starts[g]] < before && best[starts[g]] >= before && together.Any(word => word[best[starts[g]]] != word[order[starts[g]]]));
            var after = before + added.Length;
            foreach (var column in merge.Known) Longer(column, before, after);
            var longer = new int[given.Length][];
            for (var w = 0; w < given.Length; w++)
            {
                var (word, known) = (longer[w] = new int[after], words.Length > 0 ? words[w] : []);
                all.Apply(before, i => word[i] = known[i]);
            }

            words = longer;
            all.Apply(added.Length, i => Store(before + i, used[best[starts[added[i]]] - before]));
            all.Apply(better.Length, i => Store(order[starts[better[i]]], used[best[starts[better[i]]] - before]));
            Counts[merge.KnownRows] = after;
            index = run.Sorted(after, words[..Identity]);

            var news = new int[added.Length + better.Length];
            all.Apply(news.Length, i => news[i] = i < added.Length ? before + i : order[starts[better[i - added.Length]]]);
            Replace(merge.New, merge.NewRows, news);
            if (merge.KeyRows < 0) return;
            var about = Columns.Narrow(merge.Known[0]);
            if (merge.Combine == GrownCombine.Union)
            {
                Link(before, after, about);
                return;
            }

            if (merge.Index is >= 0 and var places && Columns.Narrow(places) is var place) all.Apply(added.Length, i => place[about[before + i]] = before + i);
            var changed = new int[news.Length];
            all.Apply(news.Length, i => changed[i] = about[news[i]]);
            Replace(merge.Changed, merge.ChangedRows, changed);

            void Store(int row, int candidate)
            {
                for (var c = 0; c < merge.Known.Length; c++) Copy(Columns[merge.From[c]]!, Columns[merge.Known[c]]!)(candidate, row);
                for (var w = 0; w < given.Length; w++) words[w][row] = given[w][candidate];
            }
        }

        /// <summary>Puts new members before the others of their set. Those of one set are next to each other once they are sorted by it.</summary>
        void Link(int before, int after, int[] about)
        {
            var added = after - before;
            var own = new int[added];
            all.Apply(added, i => own[i] = about[before + i]);
            var order = run.Sorted(added, [own]);
            var starts = run.Starts(order, [own]);
            var (heads, sizes) = (Columns.Narrow(merge.First), Columns.Narrow(merge.Count));
            Longer(merge.Next, before, after);
            var next = Columns.Narrow(merge.Next);
            all.Apply(added, i => next[before + order[i]] = i == 0 || own[order[i - 1]] != own[order[i]] ? heads[own[order[i]]] : before + order[i - 1]);
            var changed = new int[starts.Length - 1];
            all.Apply(changed.Length, g =>
            {
                var set = changed[g] = own[order[starts[g]]];
                heads[set] = before + order[starts[g + 1] - 1];
                sizes[set] += starts[g + 1] - starts[g];

                // One member more than the limit makes a set unknown.
                if (merge.Limit > 0 && sizes[set] > merge.Limit) sizes[set] = int.MinValue;
            });
            Replace(merge.Changed, merge.ChangedRows, changed);
        }

        void Replace(int column, int count, int[] values)
        {
            run.Release(column);
            run.Store(column, count, values);
        }

        public override bool Has(ReadOnlySpan<int> looked)
        {
            var (low, high) = (0, index.Length);
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (Compare(index[middle], looked) < 0) low = middle + 1;
                else high = middle;
            }

            return low < index.Length && Compare(index[low], looked) == 0;
        }

        int Compare(int row, ReadOnlySpan<int> looked)
        {
            for (var w = 0; w < looked.Length; w++)
                if (words[w][row] != looked[w])
                    return ((uint)words[w][row]).CompareTo((uint)looked[w]);
            return 0;
        }
    }
}
