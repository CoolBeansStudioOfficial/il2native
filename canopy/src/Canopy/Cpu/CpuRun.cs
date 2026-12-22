using System.Diagnostics;
using System.Numerics;
using Canopy.Parallel;
using Canopy.Scalar;

namespace Canopy.Cpu;

/// <summary>One run of a schedule on the processor. Each command finishes before the next begins.</summary>
class CpuRun
{
    readonly ParallelProgram program;
    readonly Schedule schedule;
    readonly Workers workers;
    readonly RunOptions options;
    readonly CpuColumns columns;
    readonly int[] counts;
    readonly Liveness liveness;
    readonly long[] ticks;
    readonly Arrays arrays;

    /// <summary>The input, which the next run may be given again.</summary>
    readonly HashSet<Array> given = new(ReferenceEqualityComparer.Instance);
    long used;
    long most;

    public CpuRun(ParallelProgram program, Workers workers, RunOptions options, Arrays arrays)
    {
        (this.program, schedule, this.workers, this.options, this.arrays) = (program, program.CpuSchedule, workers, options, arrays);
        counts = new int[schedule.Counts];
        columns = new(schedule.Columns.Length, counts);
        counts[Schedule.One] = 1;
        liveness = new(schedule, options.Capture, schedule.Commands);
        ticks = new long[schedule.Rules.Count];
    }

    // What the reference versions of commands need too.

    protected ParallelProgram Program => program;

    protected Schedule Schedule => schedule;

    protected CpuColumns Columns => columns;

    protected int[] Counts => counts;

    public DeviceResult Execute(InputColumns input)
    {
        try
        {
            var tables = 0;
            foreach (var table in schedule.Inputs) Place(table, input, ref tables);
            var start = Stopwatch.GetTimestamp();
            Execute(schedule.Commands, liveness);
            var computation = Stopwatch.GetElapsedTime(start);

            return new(RunStatus.Done, null, most, Costs())
            {
                Computation = computation,
                Facts = [.. schedule.Facts.Select(f => f.IsOutput || options.Capture ? Gather(f.Columns, counts[f.Rows]) : null)],
                Unknown = [.. schedule.Facts.Select(f => f.UnknownRows != 0 && (f.IsOutput || options.Capture) ? Gather(f.Unknown, counts[f.UnknownRows]) : null)],
                Written = schedule.Rules.Where(r => r.Bytes >= 0).ToDictionary(r => r.Name, r => columns.Bytes(r.Bytes)),
            };
        }
        catch (RunStopped stopped)
        {
            return new(stopped.Status, stopped.Message, most, Costs());
        }
    }

    /// <summary>Runs commands in order. The answer is false if one of them ended the loop they are in.</summary>
    bool Execute(IReadOnlyList<Command> commands, Liveness ends)
    {
        for (var i = 0; i < commands.Count; i++)
        {
            var command = commands[i];
            if (command is Break ending && ending.Counts.All(c => counts[c] == 0)) return false;
            var start = Stopwatch.GetTimestamp();
            Execute(command);
            if (command.Rule >= 0) ticks[command.Rule] += Stopwatch.GetTimestamp() - start;
            foreach (var column in ends.LastUsedBy(i)) Release(column);
        }

        return true;
    }

    void Execute(Loop loop)
    {
        var ends = new Liveness(loop, loop.Body);
        for (var round = 0; loop.Limit == 0 || round < loop.Limit; round++)
            if (!Execute(loop.Body, ends))
                break;
        foreach (var column in loop.Own) Release(column);
        columns.Grown.Clear();
        columns.Choice = null;
        columns.Chained.Clear();
    }

    void Execute(Carry carry)
    {
        for (var i = 0; i < carry.From.Length; i++)
        {
            Release(carry.To[i]);
            (columns[carry.To[i]], columns[carry.From[i]]) = (columns[carry.From[i]], null);
        }

        for (var i = 0; i < carry.CountsFrom.Length; i++) counts[carry.CountsTo[i]] = counts[carry.CountsFrom[i]];
    }

    void Place(TablePlace table, InputColumns input, ref int tables)
    {
        if (schedule.Columns[table.Columns[0]] == 'b')
        {
            columns[table.Columns[0]] = input.Bytes!;
            counts[table.Rows] = input.Bytes!.Length;
            Charge(input.Bytes.Length);
            return;
        }

        var rows = input.Tables[tables++];
        counts[table.Rows] = rows.Rows;
        for (var i = 0; i < table.Columns.Length; i++)
        {
            columns[table.Columns[i]] = rows[i];
            given.Add(rows[i]);
            Charge(SizeOf(rows[i]));
        }
    }

    /// <summary>A finished table's columns. A kernel may have made room for more rows than there are.</summary>
    Array[] Gather(int[] table, int rows) =>
        [.. table.Select(c => columns[c] switch
        {
            int[] narrow when narrow.Length > rows => Cut(c, narrow, rows),
            long[] wide when wide.Length > rows => Cut(c, wide, rows),
            { } whole => whole,
            null => schedule.Columns[c] == 'w' ? (Array)new long[rows] : new int[rows],
        })];

    /// <summary>The first entries of a column, so that its longer array can be used again. Another table may have the same column.</summary>
    T[] Cut<T>(int number, T[] column, int rows)
    {
        var cut = GC.AllocateUninitializedArray<T>(rows);
        workers.For(rows, (_, from, to) => column.AsSpan(from, to - from).CopyTo(cut.AsSpan(from)));
        if (!given.Contains(column)) arrays.Return(column);
        columns[number] = cut;
        return cut;
    }

    IReadOnlyList<RuleCost> Costs() =>
        [.. schedule.Rules.Select((rule, i) => rule.Cost(rule.Rows < 0 ? -1 : counts[rule.Rows], counts[rule.Rounds], TimeSpan.FromSeconds((double)ticks[i] / Stopwatch.Frequency)))];

    protected static long SizeOf(Array column) => (long)column.Length * (column switch { int[] => 4, long[] => 8, _ => 1 });

    protected void Charge(long bytes)
    {
        used += bytes;
        most = Math.Max(most, used);
        if (used > (options.Memory ?? long.MaxValue))
            throw new RunStopped(RunStatus.NeedsMoreRoom, $"The run needs at least {used} bytes.");
    }

    protected void Release(int column)
    {
        if (columns[column] is not { } array) return;
        used -= SizeOf(array);
        columns[column] = null;
        if (!given.Contains(array)) arrays.Return(array);
    }

    /// <summary>A number of rows, which must fit in an array.</summary>
    protected int Rows(long count, int bytesPerRow)
    {
        if (count > Array.MaxLength)
        {
            most = Math.Max(most, used + count * bytesPerRow);
            throw new RunStopped(RunStatus.NeedsMoreRoom, $"The run needs a table of {count} rows.");
        }

        return (int)count;
    }

    int[] Narrow(int rows)
    {
        Charge(4L * rows);
        var array = arrays.Rent<int>(rows);
        Charge(4L * (array.Length - rows));
        return array;
    }

    protected int[] NewNarrow(int column, int rows)
    {
        var array = Narrow(rows);
        columns[column] = array;
        return array;
    }

    protected long[] NewWide(int column, int rows)
    {
        columns[column] = Wide(rows);
        return columns.Wide(column);
    }

    long[] Wide(int rows)
    {
        Charge(8L * rows);
        var array = arrays.Rent<long>(rows);
        Charge(8L * (array.Length - rows));
        return array;
    }

    protected void New(int column, int rows)
    {
        if (schedule.Columns[column] == 'w') NewWide(column, rows);
        else NewNarrow(column, rows);
    }

    /// <summary>
    /// A new array for a column that is about to get it in place of what it has, which must be given back after that.
    /// </summary>
    Array Replace(int column, int rows)
    {
        if (columns[column] is { } held) used -= SizeOf(held);
        return schedule.Columns[column] == 'w' ? Wide(rows) : Narrow(rows);
    }

    void Return(int[] temporary)
    {
        used -= 4L * temporary.Length;
        arrays.Return(temporary);
    }

    protected virtual void Execute(Command command)
    {
        switch (command)
        {
            case Apply apply:
            {
                var rows = counts[apply.Rows];
                var entries = Rows((long)rows * apply.Scale, 4);
                foreach (var column in apply.Writes) New(column, entries);
                var kernel = program.Cpu[apply.Kernel];
                workers.For(rows, (_, from, to) => kernel(columns, from, to, null!));
                break;
            }

            case Keep keep: Execute(keep); break;
            case Expand expand:
                Expand(columns.Narrow(expand.Start), columns.Narrow(expand.Count), counts[expand.Rows], expand.Expanded, expand.Owner, expand.Row);
                break;
            case Sort sort:
                var order = NewNarrow(sort.Order, counts[sort.Rows]);
                SortInto([.. sort.Words.Select(columns.Narrow)], order, counts[sort.Rows]);
                break;
            case Divide divide: Execute(divide); break;
            case Pick pick:
            {
                var groups = counts[pick.Groups];
                var (starts, source) = (columns.Narrow(pick.Start), pick.Order < 0 ? null : columns.Narrow(pick.Order));
                var result = NewNarrow(pick.Row, groups);
                workers.For(groups, (_, from, to) =>
                {
                    for (var i = from; i < to; i++)
                    {
                        var place = pick.Last ? starts[i + 1] - 1 : starts[i];
                        result[i] = source is null ? place : source[place];
                    }
                });
                break;
            }

            case GroupTotal total: Execute(total); break;
            case Parallel.RunningTotal running: Execute(running); break;
            case Take take: Execute(take); break;
            case Concat concat: Execute(concat); break;
            case Scatter scatter: Execute(scatter); break;
            case Produce produce: Execute(produce); break;
            case Along along: Execute(along); break;
            case Climb climb: Execute(climb); break;
            case Ascend ascend: Execute(ascend); break;
            case Rise rise: Execute(rise); break;
            case Walk walk: Execute(walk); break;
            case Chain chain: Execute(chain); break;
            case Gather gather: Execute(gather); break;
            case Merge merge:
                if (!columns.Grown.TryGetValue(merge.Fact, out var table)) columns.Grown.Add(merge.Fact, table = new Grown(merge, columns, counts, workers, arrays, Replace));
                ((Grown)table).Add(merge);
                break;
            case Prefer prefer when counts[prefer.Improving] == 0:
                Grown[] growing = [.. prefer.Facts.Select(f => (Grown)columns.Grown[f])];
                var next = (columns.Choice ??= new(growing.Length, (f, place) => growing[f].ValueAt(place), prefer.IsLargest, isOrdered: true, workers)).Choose([.. growing.Select(g => g.New.Select(place => BestFirst.Entry(place, g.ValueAt(place))).ToArray())]);
                for (var i = 0; i < growing.Length; i++) growing[i].GoOnWith(next[i]);
                break;
            case Prefer: break;
            case Cover cover: ((Grown)columns.Grown[cover.Fact]).Cover(); break;
            case Collapse collapse:
                Components.Find(
                    columns.Narrow(collapse.From), columns.Narrow(collapse.To), counts[collapse.Links], NewNarrow(collapse.Group, counts[collapse.Rows]), counts[collapse.Rows], workers, arrays);
                break;

            case Count count:
            {
                var (kernel, numbers) = (program.Cpu[count.Kernel], NewNarrow(count.Numbers, count.Results.Length));
                Array.Clear(numbers);
                workers.For(counts[count.Rows], (_, from, to) => kernel(columns, from, to, null!));
                for (var i = 0; i < numbers.Length; i++) counts[count.Results[i]] = numbers[i];
                break;
            }

            case Mark mark: Execute(mark); break;
            case Push push: Execute(push); break;
            case Quotient quotient: counts[quotient.Result] = (int)(((long)counts[quotient.Rows] + quotient.By - 1) / quotient.By); break;
            case Unpack unpack: Execute(unpack); break;
            case Unsupported missing: throw new NotSupportedException($"The CPU back end does not have {missing.What} yet.");
            case Loop loop: Execute(loop); break;
            case Carry carry: Execute(carry); break;
            case Break: break;
            case Either either: counts[either.Result] = counts[either.Condition] == 0 ? 0 : counts[either.Rows]; break;
            case Update update:
                var changing = program.Cpu[update.Kernel];
                var isShared = workers.PartsOf(counts[update.Rows]) > 1;
                workers.For(counts[update.Rows], (_, from, to) => changing(columns, from, to, new("") { IsShared = isShared }));
                break;
            case Tally tally: counts[tally.Total] = (int)Math.Min((long)counts[tally.Total] + counts[tally.Rows], int.MaxValue); break;
            case MustEqual equal:
                if (counts[equal.Expected] != counts[equal.Actual]) throw new RunStopped(RunStatus.Defect, equal.Problem);
                break;
            case WriteBytes write: Execute(write); break;
            default: throw new NotSupportedException(command.GetType().Name);
        }
    }

    void Execute(Mark mark)
    {
        var rows = counts[mark.Rows];
        var kernel = program.Cpu[mark.Kernel];
        var parts = new CpuSpread[workers.PartsOf(rows)];
        workers.For(rows, (part, from, to) => kernel(columns, from, to, new("") { Spread = parts[part] = new() { IsShared = parts.Length > 1 } }));
        columns.Frontier = parts;
    }

    /// <summary>
    /// Lets facts spread until nothing is new. One core goes on alone while there is little to do. When there is more, all
    /// cores take some of it, and hand back what is left after a while, so none has to wait long for another.
    /// </summary>
    void Execute(Push push)
    {
        if (push.Spreads.Any(s => s.Words >= 0))
        {
            Improve(push);
            return;
        }

        const int Share = 256, Turn = 1 << 14;
        var kernel = program.Cpu[push.Kernel];
        var frontier = columns.Frontier;
        for (var all = frontier.Sum(f => (long)f.Count); all > 0; all = frontier.Sum(f => (long)f.Count))
        {
            counts[push.Rounds]++;
            var parts = workers.Count == 1 ? 1 : (int)Math.Clamp(all / Share, 1, 2 * workers.Count);
            if (parts == 1)
            {
                var only = frontier.Count == 1 ? frontier[0] : ShareOf(0, all);
                (only.IsShared, only.Left) = (false, workers.Count == 1 ? int.MaxValue : Turn);
                kernel(columns, 0, 0, new("") { Spread = only });
                frontier = [only];
                continue;
            }

            var shares = new CpuSpread[parts];
            workers.Each(parts, i =>
            {
                var share = shares[i] = ShareOf(all * i / parts, all * (i + 1) / parts);
                (share.IsShared, share.Left) = (true, Turn);
                kernel(columns, 0, 0, new("") { Spread = share });
            });
            frontier = shares;
        }

        columns.Frontier = [];

        // Some of what the cores found, counted through all of them.
        CpuSpread ShareOf(long from, long to)
        {
            var (share, before) = (new CpuSpread(), 0L);
            foreach (var part in frontier)
            {
                var (first, end) = (Math.Max(from - before, 0), Math.Min(to - before, part.Count));
                if (first < end) share.Add(part.Waiting[(2 * (int)first)..(2 * (int)end)]);
                before += part.Count;
            }

            return share;
        }
    }

    /// <summary>
    /// The same for facts with values. What a round finds waits for the next one, in which the best of it is gone on with, or
    /// all of it if better values may still come of worse ones.
    /// </summary>
    void Improve(Push push)
    {
        const int Share = 64;
        var kernel = program.Cpu[push.Kernel];
        var facts = push.Spreads;
        int[][] words = [.. facts.Select(f => f.Words < 0 ? [] : columns.Narrow(f.Words))];
        var isLargest = facts.Any(f => f.Words >= 0 && !f.IsSmallest);
        var isOrdered = push.Improving >= 0 && counts[push.Improving] == 0;
        IReadOnlyList<CpuSpread> found = [.. columns.Frontier.Select(part =>
        {
            // What was so from the start does not have its value with it.
            var first = new CpuSpread { Found = NewLists() };
            for (var i = 0; i < part.Waiting.Length; i += 2)
                if (part.Waiting[i + 1] is var row)
                    first.Found[part.Waiting[i]].Add(BestFirst.Entry(row, words[part.Waiting[i]].Length == 0 ? 0 : (uint)words[part.Waiting[i]][row]));
            return first;
        })];
        if (isOrdered)
        {
            found = [new() { Found = ImproveInOrder(push, words, isLargest, found) }];
            if (found[0].Found.All(f => f.Count == 0))
            {
                columns.Frontier = [];
                return;
            }
        }

        var choice = new BestFirst(facts.Length, (f, row) => words[f].Length == 0 ? 0 : (uint)words[f][row], isLargest, isOrdered, workers);
        while (true)
        {
            var next = choice.Choose([.. facts.Select((_, f) => found is [var only] ? only.Found[f].ToArray() : [.. found.SelectMany(part => part.Found[f])])]);
            int[] all = [.. next.SelectMany((rows, f) => rows.SelectMany(row => new[] { f, row }))];
            if (all.Length == 0) break;
            counts[push.Rounds]++;
            var parts = workers.Count == 1 ? 1 : Math.Clamp(all.Length / (2 * Share), 1, 4 * workers.Count);
            var shares = new CpuSpread[parts];
            workers.Each(parts, i =>
            {
                var (from, to) = ((int)((long)all.Length / 2 * i / parts), (int)((long)all.Length / 2 * (i + 1) / parts));
                shares[i] = new() { IsShared = parts > 1, Left = int.MaxValue, Given = new(all, 2 * from, 2 * (to - from)), Found = NewLists() };
                kernel(columns, 0, 0, new("") { Spread = shares[i] });
            });
            found = shares;
        }

        columns.Frontier = [];

        List<long>[] NewLists() => [.. facts.Select(_ => new List<long>())];
    }

    /// <summary>
    /// The same on one core, which can go on with exactly the best that waits. So each row is gone on with once. It stops when so
    /// much waits that several cores are faster, although they do some of it more than once.
    /// </summary>
    /// <returns>What is left for them.</returns>
    List<long>[] ImproveInOrder(Push push, int[][] words, bool isLargest, IReadOnlyList<CpuSpread> first)
    {
        const int Many = 1 << 15;
        var most = workers.Count == 1 ? int.MaxValue : Many;
        var kernel = program.Cpu[push.Kernel];
        var waiting = new RadixHeap(isLargest);
        List<long>[] found = [.. words.Select(_ => new List<long>())];
        foreach (var part in first)
            for (var f = 0; f < words.Length; f++)
                foreach (var entry in part.Found[f]) waiting.Add(f, entry);
        var (best, next) = (new List<(int Fact, long Entry)>(), new int[256]);
        while (waiting.Count <= most && waiting.Take(best).Count > 0)
        {
            var count = 0;
            if (2 * best.Count > next.Length) next = new int[4 * best.Count];
            foreach (var (fact, entry) in best)
            {
                // A row may have got a better value since, which waits for itself.
                var row = BestFirst.PlaceOf(entry);
                if (words[fact].Length > 0 && (uint)words[fact][row] != (uint)entry) continue;
                (next[count++], next[count++]) = (fact, row);
            }

            if (count == 0) continue;
            counts[push.Rounds]++;
            kernel(columns, 0, 0, new("") { Spread = new() { Left = int.MaxValue, Given = new(next, 0, count), Found = found } });
            for (var f = 0; f < found.Length; f++)
            {
                foreach (var entry in found[f]) waiting.Add(f, entry);
                found[f].Clear();
            }
        }

        foreach (var (fact, entry) in waiting.Rest) found[fact].Add(entry);
        return found;
    }

    void Execute(Unpack unpack)
    {
        var words = counts[unpack.Words];
        var bits = columns.Narrow(unpack.Bits);
        var places = new long[workers.PartsOf(words)];
        workers.For(words, (part, from, to) =>
        {
            for (var i = from; i < to; i++) places[part] += BitOperations.PopCount((uint)bits[i]);
        });
        var index = NewNarrow(unpack.Index, counts[unpack.Kept] = (int)Workers.Accumulate(places));
        workers.For(words, (part, from, to) =>
        {
            var at = (int)places[part];
            for (var i = from; i < to; i++)
                for (var word = (uint)bits[i]; word != 0; word &= word - 1) index[at++] = 32 * i + BitOperations.TrailingZeroCount(word);
        });
    }

    void Execute(Produce produce)
    {
        var rows = counts[produce.Rows];
        var parts = new CpuRows[workers.PartsOf(rows)];
        var (kernel, kinds) = (program.Cpu[produce.Kernel], Kinds(produce.Writes));
        workers.For(rows, (part, from, to) => kernel(columns, from, to, parts[part] = new(kinds, arrays) { IsShared = parts.Length > 1, IsSet = produce.IsSet }));
        Collect(parts, produce.Made, produce.Writes);
    }

    /// <summary>Puts the rows that several cores made one after another.</summary>
    void Collect(CpuRows[] parts, int count, int[] writes)
    {
        if (parts.Length == 1)
        {
            counts[count] = parts[0].Count;
            for (var i = 0; i < writes.Length; i++) Charge(SizeOf(columns[writes[i]] = parts[0].Columns[i]));
            return;
        }

        var places = new long[parts.Length];
        for (var i = 0; i < parts.Length; i++) places[i] = parts[i].Count;
        var made = counts[count] = Rows(Workers.Accumulate(places), Kinds(writes).Sum(k => k == 'w' ? 8 : 4));
        foreach (var column in writes) New(column, made);
        void Copy(int part)
        {
            for (var i = 0; i < writes.Length; i++)
            {
                Array.Copy(parts[part].Columns[i], 0, columns[writes[i]]!, places[part], parts[part].Count);
                arrays.Return(parts[part].Columns[i]);
            }
        }

        if (made < 1 << 14)
            for (var part = 0; part < parts.Length; part++) Copy(part);
        else
            workers.Each(parts.Length, Copy);
    }

    void Execute(Climb climb)
    {
        var rows = counts[climb.Rows];
        foreach (var column in climb.Writes) New(column, rows);
        Array.Clear(NewNarrow(climb.Done, rows));
        var kernel = program.Cpu[climb.Kernel];
        if (workers.PartsOf(rows) == 1 && Sweep()) return;

        var isLeft = workers.PartsOf(rows) == 1;
        if (!isLeft)
        {
            // Cores that climb the same long chain would all do the same work.
            var furthest = climb.Left < 0 ? 1 << 10 : FurthestOf(rows);
            workers.For(rows, (_, from, to) =>
            {
                var result = new CpuRows("") { Furthest = furthest };
                kernel(columns, from, to, result);
                if (result.IsLeft) Volatile.Write(ref isLeft, true);
            });
            if (isLeft && Sweep()) return;
            if (climb.Left >= 0)
            {
                (counts[climb.Loops], counts[climb.Left]) = (0, isLeft ? 1 : 0);
                return;
            }
        }

        var last = new CpuRows("");
        if (isLeft) kernel(columns, 0, rows, last);
        counts[climb.Loops] = last.Count;
        if (climb.Left >= 0) counts[climb.Left] = 0;

        // If every row comes after its parent, or every one before it, one core that goes over them in order is faster than
        // all of them on a long chain.
        bool Sweep()
        {
            var direction = DirectionOf(climb.Link, rows);
            if (direction == 0) return false;
            kernel(columns, 0, rows, new("") { Direction = -direction });
            counts[climb.Loops] = 0;
            if (climb.Left >= 0) counts[climb.Left] = 0;
            return true;
        }
    }

    /// <summary>
    /// How far one core may climb. Even if all climb that far on the same rows, they do little more than each row once.
    /// </summary>
    int FurthestOf(int rows) => Math.Max(1 << 10, rows / (4 * workers.Count));

    /// <summary>
    /// Which way to go over rows once to see children before their parents, or zero if there is no such way.
    /// </summary>
    int DirectionOf(int links, int rows)
    {
        var link = columns.Narrow(links);
        var (areBefore, areAfter) = (true, true);
        for (var i = 0; i < rows && (areBefore || areAfter); i++)
        {
            areBefore &= link[i] < i;
            areAfter &= link[i] < 0 || link[i] > i;
        }

        return areBefore ? -1 : areAfter ? 1 : 0;
    }

    void Execute(Rise rise)
    {
        var rows = counts[rise.Rows];
        if (rows > Rising.MostRows) throw new RunStopped(RunStatus.NeedsMoreRoom, $"A tree has {rows} rows, and one of more than {Rising.MostRows} cannot be solved from its leaves.");
        var (link, words) = (columns.Narrow(rise.Link), NewNarrow(rise.Words, rows));
        foreach (var column in rise.Writes) New(column, rows);
        var kernel = program.Cpu[rise.Kernel];
        workers.For(rows, (_, from, to) => Array.Fill(words, rise.Start, from, to - from));
        counts[rise.Loops] = 0;
        if (workers.PartsOf(rows) == 1 && DirectionOf(rise.Link, rows) is var direction and not 0)
        {
            kernel(columns, 0, rows, new("") { Direction = direction });
            return;
        }

        var isShared = workers.PartsOf(rows) > 1;
        workers.For(rows, (_, from, to) => Rising.Count(link, words, from, to, isShared));
        var solved = 0;
        workers.For(rows, (_, from, to) =>
        {
            var result = new CpuRows("") { IsShared = isShared };
            kernel(columns, from, to, result);
            Interlocked.Add(ref solved, result.Count);
        });
        counts[rise.Loops] = solved == rows ? 0 : 1;
    }

    void Execute(Ascend ascend)
    {
        var rows = counts[ascend.Rows];
        var (starts, waits) = (columns.Narrow(ascend.Start), NewNarrow(ascend.Waits, rows));
        foreach (var column in ascend.Writes) New(column, rows);
        workers.For(rows, (_, from, to) =>
        {
            for (var i = from; i < to; i++) waits[i] = starts[i + 1] - starts[i];
        });
        var kernel = program.Cpu[ascend.Kernel];
        var solved = 0;
        workers.For(rows, (_, from, to) =>
        {
            var result = new CpuRows("") { IsShared = workers.PartsOf(rows) > 1 };
            kernel(columns, from, to, result);
            Interlocked.Add(ref solved, result.Count);
        });

        // Rows in a loop wait for each other.
        counts[ascend.Loops] = solved == rows ? 0 : 1;
    }

    /// <summary>
    /// Every core marks rows upwards from where it begins, until it meets one that is marked. Then its walk ends in another
    /// one. There is a loop if a walk ends in itself, directly or through others.
    /// </summary>
    void Execute(Walk walk)
    {
        var rows = counts[walk.Rows];
        var (from, link, marks) = (columns.Narrow(walk.From), columns.Narrow(walk.Link), NewNarrow(walk.Marks, rows));

        // The walk of each row, named after the row where it begins, plus one. And where each walk ends that is not known to
        // end at a root: only those that met one of another core before that was at its own end.
        const int IsSafe = -1;
        var (walks, ends) = (Narrow(rows), Narrow(rows));
        workers.For(rows, (_, begin, end) => Array.Clear(walks, begin, end - begin));
        var isShared = workers.PartsOf(rows) > 1;
        var (hasLoop, isOpen) = (false, false);
        workers.For(rows, (_, begin, end) =>
        {
            for (var i = begin; i < end; i++)
            {
                if (from[i] == 0 || walks[i] != 0) continue;
                Volatile.Write(ref ends[i], i);
                var (row, met) = (i, 0);
                while (row >= 0)
                {
                    met = walks[row];
                    if (met == 0 && isShared) met = Interlocked.CompareExchange(ref walks[row], i + 1, 0);
                    else if (met == 0) walks[row] = i + 1;
                    if (met != 0) break;
                    row = link[row];
                }

                if (row >= 0 && met == i + 1) Volatile.Write(ref hasLoop, true);
                else if (row < 0 || Volatile.Read(ref ends[met - 1]) == IsSafe) Volatile.Write(ref ends[i], IsSafe);
                else
                {
                    Volatile.Write(ref ends[i], met - 1);
                    Volatile.Write(ref isOpen, true);
                }
            }
        });
        for (var i = 0; isOpen && !hasLoop && i < rows; i++)
        {
            if (walks[i] != i + 1) continue;
            var (at, steps) = (i, 0);
            for (; ends[at] != IsSafe && steps <= rows; steps++) at = ends[at];
            hasLoop = steps > rows;
            for (at = i; !hasLoop && ends[at] != IsSafe;) (at, ends[at]) = (ends[at], IsSafe);
        }

        counts[walk.Loops] = hasLoop ? 1 : 0;
        workers.For(rows, (_, begin, end) =>
        {
            for (var i = begin; i < end; i++) marks[i] = walks[i] == 0 ? 0 : 1;
        });
        Return(walks);
        Return(ends);
    }

    void Execute(Along along)
    {
        var rows = counts[along.Rows];
        var parts = workers.PartsOf(rows);
        var starts = new long[parts][];
        starts[0] = new long[along.States[0].Length + along.Totals];
        if (along.Measure >= 0 && parts > 1) Measure(along, rows, starts);
        var made = new CpuRows[parts];
        var kernel = program.Cpu[along.Kernel];
        foreach (var result in along.Results.Where(r => r.Every >= 0))
        {
            counts[result.Rows] = counts[result.Every];
            foreach (var column in result.Columns) New(column, counts[result.Every]);
        }

        workers.For(rows, (part, from, to) => kernel(columns, from, to, made[part] = new("")
        {
            Carried = starts[part] ?? [],
            IsShared = parts > 1,
            Results = [.. along.Results.Select(r => r.Bytes < 0 && r.Every < 0 ? new CpuRows(Kinds(r.Columns), arrays) : null!)],
            Written = [.. along.Results.Select(r => r.Bytes < 0 ? null! : new CpuBytes())],
        }));
        for (var i = 0; i < along.Results.Length; i++)
        {
            var (result, at) = (along.Results[i], i);
            if (result.Every >= 0) continue;
            if (result.Bytes < 0)
            {
                Collect([.. made.Select(m => m.Results[at])], result.Rows, result.Columns);
                continue;
            }

            var output = new byte[counts[result.Rows] = Rows(made.Sum(m => (long)m.Written[at].Count), 1)];
            Charge(output.Length);
            columns[result.Bytes] = output;
            var place = 0;
            foreach (var part in made)
            {
                part.Written[at].Written.CopyTo(output.AsSpan(place));
                place += part.Written[at].Count;
            }
        }
    }

    protected string Kinds(int[] of) => string.Concat(of.Select(c => schedule.Columns[c]));

    /// <summary>
    /// Finds what is carried to each part. Each part is solved for every state that could reach it. States soon lead to
    /// the same one, and from then on there is only one to follow.
    /// </summary>
    void Measure(Along along, int rows, long[][] starts)
    {
        var kernel = program.Cpu[along.Measure];
        var size = along.States[0].Length;
        var maps = new long[starts.Length][][];
        workers.For(rows, (part, from, to) =>
        {
            // The first part begins with the start itself, and nothing follows the last.
            if (part == starts.Length - 1) return;
            var all = part == 0 ? [starts[0].ToArray()] : along.States.Select(s => (long[])[.. s, .. new long[along.Totals]]).ToArray();
            for (var step = 256; from < to; step *= 2)
            {
                var end = Math.Min(to, from + step);
                var isOne = all.All(a => a.AsSpan(0, size).SequenceEqual(all[0].AsSpan(0, size)));
                if (isOne)
                {
                    // Everything that differs from here on is how much there was before.
                    var one = (long[])[.. all[0].Take(size), .. new long[along.Totals]];
                    kernel(columns, from, to, new("") { Carried = one });
                    foreach (var carried in all)
                    {
                        one.AsSpan(0, size).CopyTo(carried);
                        for (var t = size; t < one.Length; t++) carried[t] = unchecked(carried[t] + one[t]);
                    }

                    break;
                }

                foreach (var carried in all) kernel(columns, from, end, new("") { Carried = carried });
                from = end;
            }

            maps[part] = all;
        });
        for (var part = 1; part < starts.Length; part++)
        {
            var before = starts[part - 1];
            var which = part == 1 ? 0 : Array.FindIndex(along.States, s => s.AsSpan().SequenceEqual(before.AsSpan(0, size)));
            starts[part] = [.. maps[part - 1][which]];
            if (part > 1)
                for (var t = size; t < before.Length; t++) starts[part][t] = unchecked(starts[part][t] + before[t]);
        }
    }

    /// <summary>Puts rows into the lists of rows with the same hash. Rows that are in one already stay there.</summary>
    void Execute(Chain chain)
    {
        var (rows, before) = (counts[chain.Rows], columns.Chained.GetValueOrDefault(chain.Heads));
        if (columns[chain.Heads] is null || rows > columns.Narrow(chain.Next).Length)
        {
            var room = columns[chain.Heads] is null ? rows : Math.Max(rows, 2 * columns.Narrow(chain.Next).Length);
            before = 0;
            foreach (var word in chain.Words) Renew(word);
            Renew(chain.Next);
            if (columns[chain.Heads] is not null) Release(chain.Heads);
            var lists = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(2 * room, 16));
            Charge(4L * lists);
            columns[chain.Heads] = GC.AllocateUninitializedArray<int>(lists);
            Array.Fill(columns.Narrow(chain.Heads), -1);

            void Renew(int column)
            {
                var held = columns[column];
                columns[column] = Replace(column, Math.Max(room, 1));
                if (held is not null) arrays.Return(held);
            }
        }

        var kernel = program.Cpu[chain.Kernel];
        var (words, heads, next) = (chain.Words.Select(columns.Narrow).ToArray(), columns.Narrow(chain.Heads), columns.Narrow(chain.Next));
        workers.For(rows - before, (_, from, to) =>
        {
            kernel(columns, before + from, before + to, null!);
            for (var i = before + from; i < before + to; i++)
            {
                var hash = 0u;
                foreach (var word in words) hash = CpuColumns.Hash(hash, word[i]);
                ref var head = ref heads[CpuColumns.Slot(hash, heads.Length)];
                next[i] = Interlocked.Exchange(ref head, i);
            }
        });
        columns.Chained[chain.Heads] = rows;
    }

    void Execute(Gather gather)
    {
        // There is always a place to look in, even if it is empty.
        var (rows, places) = (counts[gather.Rows], Math.Max(counts[gather.Places], 1));
        var (keys, starts) = (columns.Narrow(gather.Key), NewNarrow(gather.Start, places + 1));
        var values = gather.Value < 0 ? null : columns.Narrow(gather.Value);
        Lists.Make(keys, values, rows, places, starts, total => NewNarrow(gather.Members, total), workers, arrays);
    }

    void Execute(Keep keep)
    {
        var rows = counts[keep.Rows];
        var flags = columns.Narrow(keep.Flags);
        var places = new long[workers.PartsOf(rows)];
        workers.For(rows, (part, from, to) =>
        {
            var (kept, i) = (Vector<int>.Zero, from);
            for (; i <= to - Vector<int>.Count; i += Vector<int>.Count) kept += new Vector<int>(flags, i);
            var rest = Vector.Sum(kept);
            for (; i < to; i++) rest += flags[i];
            places[part] = rest;
        });
        var index = NewNarrow(keep.Index, counts[keep.Kept] = (int)Workers.Accumulate(places));
        workers.For(rows, (part, from, to) =>
        {
            // Whether a row stays cannot be foreseen, so every one is written, and the next one over it if it does not.
            var (at, end) = ((int)places[part], part + 1 < places.Length ? (int)places[part + 1] : counts[keep.Kept]);
            for (var i = from; at < end; i++)
            {
                index[at] = i;
                at += flags[i];
            }
        });
    }

    void Expand(int[] starts, int[] sizes, int rows, int expanded, int ownerColumn, int rowColumn)
    {
        var places = new long[workers.PartsOf(rows)];
        workers.For(rows, (part, from, to) =>
        {
            var total = 0L;
            for (var i = from; i < to; i++) total += sizes[i];
            places[part] = total;
        });
        counts[expanded] = Rows(Workers.Accumulate(places), 8);
        var owners = NewNarrow(ownerColumn, counts[expanded]);
        var members = NewNarrow(rowColumn, counts[expanded]);
        workers.For(rows, (part, from, to) =>
        {
            var at = (int)places[part];
            for (var i = from; i < to; i++)
                for (var j = 0; j < sizes[i]; j++, at++)
                    (owners[at], members[at]) = (i, starts[i] + j);
        });
    }

    /// <summary>Sorts by one byte of one word at a time, from the last to the first.</summary>
    void SortInto(int[][] words, int[] order, int rows)
    {
        const int Digits = 256;
        workers.For(rows, (_, from, to) =>
        {
            for (var i = from; i < to; i++) order[i] = i;
        });
        if (rows < 2) return;

        var parts = workers.PartsOf(rows);
        int[] keys = Narrow(rows), nextKeys = Narrow(rows), source = order, target = Narrow(rows);
        var spare = target;
        var differs = new int[parts];
        var places = new int[parts * Digits];
        for (var w = words.Length - 1; w >= 0; w--)
        {
            var (word, from0, to0) = (words[w], source, keys);
            workers.For(rows, (part, from, to) =>
            {
                var (first, bits) = (word[0], 0);
                for (var i = from; i < to; i++) bits |= (to0[i] = word[from0[i]]) ^ first;
                differs[part] = bits;
            });
            var different = differs.Aggregate(0, (all, bits) => all | bits);
            for (var shift = 0; shift < 32; shift += 8)
            {
                if ((different >>> shift & 0xFF) == 0) continue;
                var (from1, keys1, to1, keys2, by) = (source, keys, target, nextKeys, shift);
                Array.Clear(places);
                workers.For(rows, (part, from, to) =>
                {
                    var own = places.AsSpan(part * Digits, Digits);
                    for (var i = from; i < to; i++) own[keys1[i] >>> by & 0xFF]++;
                });
                var place = 0;
                for (var digit = 0; digit < Digits; digit++)
                    for (var part = 0; part < parts; part++)
                        (places[part * Digits + digit], place) = (place, place + places[part * Digits + digit]);
                workers.For(rows, (part, from, to) =>
                {
                    var own = places.AsSpan(part * Digits, Digits);
                    for (var i = from; i < to; i++)
                    {
                        var at = own[keys1[i] >>> by & 0xFF]++;
                        (to1[at], keys2[at]) = (from1[i], keys1[i]);
                    }
                });
                (source, target, keys, nextKeys) = (target, source, nextKeys, keys);
            }
        }

        if (!ReferenceEquals(source, order)) Array.Copy(source, order, rows);
        Return(keys);
        Return(nextKeys);
        Return(spare);
    }

    void Execute(Divide divide)
    {
        var rows = counts[divide.Rows];
        var order = divide.Order < 0 ? null : columns.Narrow(divide.Order);
        int[][] words = [.. divide.Words.Select(columns.Narrow)];
        var places = new long[workers.PartsOf(rows)];
        workers.For(rows, (part, from, to) =>
        {
            var begins = 0L;
            for (var i = from; i < to; i++) begins += Begins(i) ? 1 : 0;
            places[part] = begins;
        });
        var groups = counts[divide.Groups] = (int)Workers.Accumulate(places);
        var starts = NewNarrow(divide.Start, groups + 1);
        workers.For(rows, (part, from, to) =>
        {
            var at = (int)places[part];
            for (var i = from; i < to; i++)
                if (Begins(i))
                    starts[at++] = i;
        });
        starts[groups] = rows;

        bool Begins(int i)
        {
            if (i == 0) return true;
            var (row, before) = order is null ? (i, i - 1) : (order[i], order[i - 1]);
            foreach (var word in words)
                if (word[row] != word[before])
                    return true;
            return false;
        }
    }

    void Execute(GroupTotal total)
    {
        var values = columns.Wide(total.Value);
        var order = total.Order < 0 ? null : columns.Narrow(total.Order);
        var starts = columns.Narrow(total.Start);
        var totals = NewWide(total.Total, counts[total.Groups]);
        Array.Clear(totals);
        workers.For(counts[total.Rows], (_, from, to) =>
        {
            if (from == to) return;
            var group = Array.BinarySearch(starts, 0, counts[total.Groups] + 1, from);
            if (group < 0) group = ~group - 1;
            while (from < to)
            {
                var end = Math.Min(to, starts[group + 1]);
                var sum = 0L;
                for (; from < end; from++) sum = unchecked(sum + values[order is null ? from : order[from]]);
                Interlocked.Add(ref totals[group++], sum);
            }
        });
    }

    void Execute(Parallel.RunningTotal running)
    {
        var rows = counts[running.Rows];
        var amounts = columns.Wide(running.Amount);
        var before = NewWide(running.Before, rows);
        var places = new long[workers.PartsOf(rows)];
        workers.For(rows, (part, from, to) =>
        {
            var sum = 0L;
            for (var i = from; i < to; i++) sum = unchecked(sum + amounts[i]);
            places[part] = sum;
        });
        Workers.Accumulate(places);
        workers.For(rows, (part, from, to) =>
        {
            var sum = places[part];
            for (var i = from; i < to; i++) (before[i], sum) = (sum, unchecked(sum + amounts[i]));
        });
    }

    void Execute(Take take)
    {
        var index = columns.Narrow(take.Index);
        var rows = counts[take.Rows];
        for (var c = 0; c < take.From.Length; c++)
        {
            var (from, to) = (take.From[c], take.To[c]);
            New(to, rows);
            workers.For(rows, schedule.Columns[from] == 'w' ? Copy(columns.Wide(from), columns.Wide(to)) : Copy(columns.Narrow(from), columns.Narrow(to)));
        }

        Action<int, int, int> Copy<T>(T[] source, T[] target) => (_, from, to) =>
        {
            for (var i = from; i < to; i++) target[i] = source[index[i]];
        };
    }

    void Execute(Concat concat)
    {
        var total = Rows(concat.Rows.Sum(r => (long)counts[r]), 4);
        counts[concat.Total] = total;
        for (var c = 0; c < concat.To.Length; c++)
        {
            New(concat.To[c], total);
            var at = 0;
            for (var part = 0; part < concat.Rows.Length; part++)
            {
                var rows = counts[concat.Rows[part]];
                Array.Copy(columns[concat.From[part][c]]!, 0, columns[concat.To[c]]!, at, rows);
                at += rows;
            }
        }
    }

    void Execute(Scatter scatter)
    {
        var places = counts[scatter.Places];
        if (schedule.Columns[scatter.Result] == 'w')
        {
            if (scatter.Rest is { } wideRest) Array.Fill(NewWide(scatter.Result, places), wideRest);
            var (wide, where, from64) = (columns.Wide(scatter.Result), scatter.At < 0 ? [] : columns.Narrow(scatter.At), scatter.Value < 0 ? [] : columns.Wide(scatter.Value));
            workers.For(counts[scatter.Rows], (_, from, to) =>
            {
                for (var i = from; i < to; i++) wide[where[i]] = from64[i];
            });
            return;
        }

        if (scatter.Rest is { } rest) Array.Fill(NewNarrow(scatter.Result, places), rest);
        var result = columns.Narrow(scatter.Result);
        var at = scatter.At < 0 ? [] : columns.Narrow(scatter.At);
        var values = scatter.Value < 0 ? null : columns.Narrow(scatter.Value);
        workers.For(counts[scatter.Rows], (_, from, to) =>
        {
            for (var i = from; i < to; i++) result[scatter.At < 0 ? i : at[i]] = values is null ? i : values[i];
        });
    }

    void Execute(WriteBytes write)
    {
        var pieces = counts[write.Rows] * write.Pieces;
        var (lengths, first, second, third) = (columns.Narrow(write.Length), columns.Narrow(write.First), columns.Narrow(write.Second), columns.Narrow(write.Third));
        var input = write.Input < 0 ? [] : columns.Bytes(write.Input);
        var places = new long[workers.PartsOf(pieces)];
        workers.For(pieces, (part, from, to) =>
        {
            var size = 0L;
            for (var i = from; i < to; i++) size += lengths[i];
            places[part] = size;
        });
        var output = new byte[counts[write.Size] = Rows(Workers.Accumulate(places), 1)];
        Charge(output.Length);
        columns[write.Output] = output;
        workers.For(pieces, (part, from, to) =>
        {
            Span<int> words = stackalloc int[3];
            var at = (int)places[part];
            for (var i = from; i < to; at += lengths[i], i++)
            {
                if ((uint)third[i] == WriteBytes.IsRange)
                {
                    input.AsSpan(first[i], lengths[i]).CopyTo(output.AsSpan(at));
                    continue;
                }

                (words[0], words[1], words[2]) = (first[i], second[i], third[i]);
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(words)[..lengths[i]].CopyTo(output.AsSpan(at));
            }
        });
    }
}
