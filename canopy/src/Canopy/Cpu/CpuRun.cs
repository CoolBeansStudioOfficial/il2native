using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Canopy.Parallel;
using Canopy.Scalar;

namespace Canopy.Cpu;

/// <summary>One run of a schedule on the processor. Each command finishes before the next begins.</summary>
partial class CpuRun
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
        columns = new(schedule.Columns.Length, counts) { Bounds = workers.Bounds };
        counts[Schedule.One] = 1;
        liveness = options.Capture ? new(schedule, true, schedule.Commands) : schedule.Ends;
        ticks = new long[schedule.Rules.Count];
    }

    // What the reference versions of commands need too.

    protected ParallelProgram Program => program;

    protected Schedule Schedule => schedule;

    protected CpuColumns Columns => columns;

    protected int[] Counts => counts;

    public DeviceResult Execute(InputColumns input)
    {
        var start = 0L;
        try
        {
            var tables = 0;
            foreach (var table in schedule.Inputs) Place(table, input, ref tables);
            start = Stopwatch.GetTimestamp();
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
            return new(stopped.Status, stopped.Message, most, Costs()) { Computation = start == 0 ? default : Stopwatch.GetElapsedTime(start) };
        }
    }

    /// <summary>Runs commands in order. The answer is false if one of them ended the loop they are in.</summary>
    protected bool Execute(IReadOnlyList<Command> commands, Liveness ends, CpuRound? round = null)
    {
        for (var i = 0; i < commands.Count; i++)
        {
            if (round is not null && round.From(i) is var idle && AreNone(idle.Rows))
            {
                LeaveOut(idle);
                i = idle.End - 1;
                continue;
            }

            var command = commands[i];
            list = commands;
            if (command is Break ending && ending.Counts.All(c => counts[c] == 0)) return false;
            var start = options.TimeRules ? Stopwatch.GetTimestamp() : 0;
            Execute(command);
            if (columns.Problem is { } problem) throw new RunStopped(RunStatus.Defect, problem);
            if (options.TimeRules && command.Rule >= 0) ticks[command.Rule] += Stopwatch.GetTimestamp() - start;
            foreach (var column in ends.LastUsedBy(i)) Release(column);
        }

        return true;
    }

    /// <summary>The commands that are being run.</summary>
    IReadOnlyList<Command> list = [];

    /// <summary>For each sort whether the groups it makes can be found without it: the commands that want them.</summary>
    readonly Dictionary<Sort, (Divide Divide, List<Command> Parts)?> groupable = new(ReferenceEqualityComparer.Instance);

    /// <summary>Groups that were found without sorting, and how many of the commands that want them are left.</summary>
    sealed class Grouped(int order, int rows, int[] ids, int[] firsts)
    {
        public readonly int Order = order, Rows = rows;
        public readonly int[] Ids = ids, Firsts = firsts;
        public int Start = -1, Left;
    }

    /// <summary>By the order that they are instead of. The sorts of several tables may all come before what wants their groups.</summary>
    readonly Dictionary<int, Grouped> grouped = [];

    bool AreNone(int[] rows)
    {
        foreach (var count in rows)
            if (counts[count] != 0)
                return false;
        return true;
    }

    void LeaveOut(CpuRound.Idle idle)
    {
        foreach (var made in idle.Made) counts[made] = 0;
        foreach (var column in idle.Empty)
        {
            Release(column);
            columns[column] = schedule.Columns[column] == 'w' ? Array.Empty<long>() : Array.Empty<int>();
        }

        foreach (var column in idle.Ends) Release(column);
    }

    void Execute(Loop loop)
    {
        var round = loop.Round;
        for (var i = 0; loop.Limit == 0 || i < loop.Limit; i++)
            if (!Execute(loop.Body, round.Ends, round))
                break;
        foreach (var column in loop.Own) Release(column);
        foreach (var table in columns.Grown.Values) (table as Grown)?.Release();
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

    /// <summary>Makes a column that says of each row which it is, unless nothing reads it.</summary>
    void MakeNumbers(int column, int rows)
    {
        if (schedule.Numbers.TryGetValue(column, out var isRead) && !isRead) return;
        var numbers = NewNarrow(column, rows);
        workers.For(rows, (_, from, to) =>
        {
            var i = from;
            for (; i <= to - Vector<int>.Count; i += Vector<int>.Count) (new Vector<int>(i) + Vector<int>.Indices).CopyTo(numbers, i);
            for (; i < to; i++) numbers[i] = i;
        });
    }

    /// <summary>
    /// A finished table's columns. A kernel may have made room for more rows than there are. New memory takes longer to get than to write, so a large column that is little longer is handed out as it
    /// is, and otherwise its rows are copied and it is used again.
    /// </summary>
    FinishedColumns Gather(int[] table, int rows) =>
        new(rows, [.. table.Select(c => columns[c] switch
        {
            null when schedule.Numbers.ContainsKey(c) => null,
            { } column when column.Length == rows || (rows >= Arrays.Large && column.Length - rows <= rows / 4) => column,
            int[] narrow => Cut(c, narrow, rows),
            long[] wide => Cut(c, wide, rows),
            { } whole => whole,
            null => schedule.Columns[c] == 'w' ? (Array)new long[rows] : new int[rows],
        })]);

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
        [.. schedule.Rules.Select((rule, i) => rule.Cost(rule.Rows < 0 ? -1 : counts[rule.Rows] + folded.GetValueOrDefault(rule.Rows), counts[rule.Rounds], TimeSpan.FromSeconds((double)ticks[i] / Stopwatch.Frequency)))];

    protected static long SizeOf(Array column) => (long)column.Length * (column switch { int[] => 4, long[] => 8, _ => 1 });

    /// <summary>
    /// How many bytes were asked for of each array that may be longer. An array that is used again, or whose room was guessed from runs before, has as many entries as it happens to have. Only what was
    /// asked for counts, so that what a run says that it needs, and whether it has enough, depends on its input and its options alone.
    /// </summary>
    readonly Dictionary<Array, long> asked = new(ReferenceEqualityComparer.Instance);

    /// <summary>Counts an array for as many bytes as were asked for.</summary>
    void Hold(Array array, long bytes)
    {
        asked[array] = bytes;
        Charge(bytes);
    }

    /// <summary>Counts it no longer.</summary>
    void LetGo(Array array) => used -= asked.Remove(array, out var bytes) ? bytes : SizeOf(array);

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
        if (sorted?.Order == column || sameWords == column) Forget();
        LetGo(array);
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
        // Whether there is enough is asked before it is taken.
        Charge(4L * rows);
        var array = arrays.Rent<int>(rows);
        asked[array] = 4L * rows;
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
        asked[array] = 8L * rows;
        return array;
    }

    protected void New(int column, int rows)
    {
        if (schedule.Columns[column] == 'w') NewWide(column, rows);
        else NewNarrow(column, rows);
    }

    /// <summary>A new column of zeros. One of bytes is zero when it is made.</summary>
    protected void NewCleared(int column, int rows)
    {
        if (schedule.Columns[column] != 's')
        {
            Array.Clear(NewNarrow(column, rows));
            return;
        }

        Charge(rows);
        columns[column] = new byte[rows];
    }

    /// <summary>
    /// A new array for a column that is about to get it in place of what it has, which must be given back after that.
    /// </summary>
    Array Replace(int column, int rows)
    {
        if (columns[column] is { } held) LetGo(held);
        return schedule.Columns[column] == 'w' ? Wide(rows) : Narrow(rows);
    }

    void Return(Array temporary)
    {
        LetGo(temporary);
        arrays.Return(temporary);
    }

    protected virtual void Execute(Command command)
    {
        switch (command)
        {
            case Apply apply:
            {
                var rows = counts[apply.Rows];
                for (var i = 0; i < apply.Writes.Length; i++) New(apply.Writes[i], Rows((long)rows * apply.ScaleOf(i), 4));
                var kernel = program.Cpu[apply.Kernel];
                workers.For(rows, (_, from, to) => Run(kernel, from, to, null!));
                break;
            }

            case Keep keep: Execute(keep); break;
            case Expand expand:
                Expand(columns.Narrow(expand.Start), columns.Narrow(expand.Count), counts[expand.Rows], expand.Expanded, expand.Owner, expand.Row);
                break;
            case Close close: Execute(close); break;
            case Sort sort:
                if (!ByTable(sort)) Execute(sort);
                break;
            case Divide divide when grouped.TryGetValue(divide.Order, out var found):
                (found.Start, counts[divide.Groups]) = (divide.Start, found.Firsts.Length);
                break;
            case Divide divide: Execute(divide); break;
            case Pick pick when grouped.TryGetValue(pick.Order, out var found) && pick.Start == found.Start:
                if (pick.Last) Best(pick.Row, [], true, found);
                else found.Firsts.CopyTo(NewNarrow(pick.Row, found.Firsts.Length), 0);
                Used(found);
                break;
            case PickBest best when grouped.TryGetValue(best.Order, out var found) && best.Start == found.Start:
                Best(best.Row, [.. best.Words.Select(columns.Narrow)], best.Last, found);
                Used(found);
                break;
            case GroupTotal total when grouped.TryGetValue(total.Order, out var found) && total.Start == found.Start:
                Total(total, found);
                Used(found);
                break;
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

            case PickBest best: Execute(best); break;
            case GroupTotal total: Execute(total); break;
            case Parallel.RunningTotal running: Execute(running); break;
            case Take take: Execute(take); break;
            case Concat concat: Execute(concat); break;
            case Scatter numbers when schedule.Numbers.ContainsKey(numbers.Result): MakeNumbers(numbers.Result, counts[numbers.Rows]); break;
            case Scatter scatter: Execute(scatter); break;
            case Produce produce: Execute(produce); break;
            case Along along: Execute(along); break;
            case Climb climb: Execute(climb); break;
            case Ascend ascend: Execute(ascend); break;
            case Rise rise: Execute(rise); break;
            case Walk walk: Execute(walk); break;
            case Chain chain: Execute(chain); break;
            case Gather gather: Execute(gather); break;
            case Lookup lookup: Execute(lookup); break;
            case Compose compose: Execute(compose); break;
            case Settle settle: Execute(settle); break;
            case Merge merge:
                if (!columns.Grown.TryGetValue(merge.Fact, out var table)) columns.Grown.Add(merge.Fact, table = new Grown(merge, columns, counts, workers, arrays, Replace));
                ((Grown)table).Add(merge);
                break;
            case Prefer prefer when counts[prefer.Improving] == 0:
                Grown[] growing = [.. prefer.Facts.Select(f => (Grown)columns.Grown[f])];
                var next = (columns.Choice ??= new(growing.Length, (f, place) => growing[f].ValueAt(place), prefer.IsLargest, isOrdered: true, workers, few: workers.Bounds.PreferredFew)).Choose([.. growing.Select(g => g.New.Select(place => BestFirst.Entry(place, g.ValueAt(place))).ToArray())]);
                for (var i = 0; i < growing.Length; i++) growing[i].GoOnWith(next[i]);
                break;
            case Prefer: break;
            case Cover cover: ((Grown)columns.Grown[cover.Fact]).Cover(); break;
            case Collapse { IsEitherWay: true } collapse:
                Components.Unite(columns.Narrow(collapse.From), columns.Narrow(collapse.To), counts[collapse.Links], NewNarrow(collapse.Group, counts[collapse.Rows]), counts[collapse.Rows], workers);
                break;
            case Collapse collapse:
                Components.Find(
                    columns.Narrow(collapse.From), columns.Narrow(collapse.To), counts[collapse.Links], NewNarrow(collapse.Group, counts[collapse.Rows]), counts[collapse.Rows], workers, arrays);
                break;

            case Count count:
            {
                var (kernel, numbers) = (program.Cpu[count.Kernel], NewNarrow(count.Numbers, count.Results.Length));
                Array.Clear(numbers);
                workers.For(counts[count.Rows], (_, from, to) => Run(kernel, from, to, null!));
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
            case Either either: counts[either.Result] = counts[either.Condition] == 0 == (either.IfNone == true) ? counts[either.Rows] : 0; break;
            case Update update:
                var changing = program.Cpu[update.Kernel];
                var isShared = workers.PartsOf(counts[update.Rows]) > 1;
                workers.For(counts[update.Rows], (_, from, to) => Run(changing, from, to, new("") { IsShared = isShared }));
                break;
            case Tally tally: counts[tally.Total] = (int)Math.Min((long)counts[tally.Total] + counts[tally.Rows] + folded.GetValueOrDefault(tally.Rows), int.MaxValue); break;
            case MustEqual equal:
                if (counts[equal.Expected] != counts[equal.Actual]) throw new RunStopped(RunStatus.Defect, equal.Problem);
                break;
            case WriteBytes write: Execute(write); break;
            default: throw new NotSupportedException(command.GetType().Name);
        }
    }

    /// <summary>Runs a kernel. One without rows stays alone, because .NET translates a method when it is first called and that takes longer than most kernels.</summary>
    void Run(CpuKernel kernel, int from, int to, CpuRows made)
    {
        if (from < to) kernel(columns, from, to, made);
    }

    void Execute(Mark mark)
    {
        var rows = counts[mark.Rows];
        var kernel = program.Cpu[mark.Kernel];
        var factRows = mark.Swept >= 0 ? counts[mark.SweptRows] : 0;
        var all = mark.Waiting >= 0 ? (int)Math.Min((long)rows + counts[mark.Waiting], int.MaxValue) : rows;
        if (mark.Swept >= 0 && all > (long)workers.Bounds.SweptLinks * factRows)
        {
            columns.Frontier = Sweep();
            return;
        }

        var parts = Over(rows, false);

        // The lists are needed, so what waits is not gone over. A kernel of rows that could be gone over again may say what is so by bits alone.
        if (mark.Swept >= 0)
        {
            counts[mark.Left] = 1;
            if (parts.All(p => p.Count == 0)) parts = Waiting(columns.Narrow(mark.Swept), null);
        }

        columns.Frontier = parts;

        CpuSpread[] Over(int count, bool onlyMarks)
        {
            var made = new CpuSpread[workers.PartsOf(count)];
            workers.For(count, (part, from, to) => Run(kernel, from, to, new("") { Spread = made[part] = new() { IsShared = made.Length > 1, OnlyMarks = onlyMarks } }));
            return made;
        }

        // Goes over the rows of all rules again while that finds much that is new, or ever less, before anyone builds the lists of those that wait, as the
        // cards do. A pass reads the rows one after another, so where they are many for each row of the fact, and lead far in few passes, it costs less
        // than the lists and the queue. What a pass finds is told by the bits before and after it, so that no core lists it. Only what the last pass has
        // found has not been gone on with.
        CpuSpread[] Sweep()
        {
            const int Passes = 17, Much = 64, Less = 8, More = 2;
            var bits = columns.Narrow(mark.Swept);
            var words = (factRows + 31) / 32;
            var known = arrays.Rent<int>(words);
            var (previous, found, spare) = (0L, 0L, More);
            for (var pass = 0; pass < Passes; pass++)
            {
                Array.Copy(bits, known, words);
                Over(all, true);
                found = New(bits, known);

                // Where little is left, and less than before, the lists for it would cost as much as several passes, and one or two are mostly enough.
                if (found == 0 || (found * Much <= factRows && previous <= found * Less && (previous <= found || spare-- == 0))) break;
                previous = found;
            }

            // Nothing is left to spread, so no lists are needed.
            counts[mark.Left] = (int)Math.Min(found, int.MaxValue);
            CpuSpread[] left = found == 0 ? [] : Waiting(bits, known);
            arrays.Return(known);
            return left;
        }

        // The rows that have a bit, and had none before, as what waits for the one fact that there is.
        CpuSpread[] Waiting(int[] bits, int[]? known)
        {
            var words = (factRows + 31) / 32;
            var made = new CpuSpread[workers.PartsOf(words)];
            workers.For(words, (part, from, to) =>
            {
                var spread = made[part] = new() { IsShared = made.Length > 1 };
                Span<int> one = [0, 0];
                for (var i = from; i < to; i++)
                    for (var word = (uint)(bits[i] & ~(known is null ? 0 : known[i])); word != 0; word &= word - 1)
                    {
                        one[1] = 32 * i + BitOperations.TrailingZeroCount(word);
                        spread.Add(one);
                    }
            });
            return made;
        }

        long New(int[] bits, int[] known)
        {
            var words = (factRows + 31) / 32;
            var sums = new long[workers.PartsOf(words)];
            workers.For(words, (part, from, to) =>
            {
                var sum = 0L;
                for (var i = from; i < to; i++) sum += BitOperations.PopCount((uint)(bits[i] & ~known[i]));
                sums[part] = sum;
            });
            return sums.Sum();
        }
    }

    /// <summary>
    /// Lets facts spread until nothing is new. One core goes on alone while there is little to do. When there is more, all
    /// cores take some of it, and hand back what is left after a while, so none has to wait long for another.
    /// </summary>
    /// <summary>The searches for values that have run.</summary>
    readonly HashSet<Push> spreadOnce = new(ReferenceEqualityComparer.Instance);

    void Execute(Push push)
    {
        if (push.Searches >= 0)
        {
            Search(push);
            return;
        }

        if (push.Spreads.Any(s => s.Words >= 0))
        {
            // A row with a value has the fact, so its bit is only needed by who asks for it while values spread. Without such the rows get theirs at the end, all at once: that goes over all rows,
            // so it is for the first time in a run, when as many had to be cleared. On one core searches took 2 to 3 % less (2026-12-30).
            var isUnmarked = push.Spreads.All(f => f.Words < 0 || !push.Reads.Contains(f.Known)) && spreadOnce.Add(push);
            Improve(push, isUnmarked);
            if (!isUnmarked) return;
            foreach (var f in push.Spreads)
                if (f.Words >= 0) CpuSpread.MarkAll(columns.Narrow(f.Known), columns.Narrow(f.Words), counts[f.Rows], f.IsSmallest, workers);
            return;
        }

        var (Share, Turn) = (workers.Bounds.PushShare, workers.Bounds.PushTurn);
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
    /// The same for facts with values. Where a value only gets worse along a link, one core goes in order, and several go on
    /// together without rounds (<see cref="BestTogether"/>). Where better values may still come of worse ones, what a round
    /// finds waits for the next one.
    /// </summary>
    /// <param name="isUnmarked">See <see cref="CpuSpread.IsUnmarked"/>.</param>
    void Improve(Push push, bool isUnmarked)
    {
        var Share = workers.Bounds.ImproveShare;
        var kernel = program.Cpu[push.Kernel];
        var facts = push.Spreads;
        int[][] words = [.. facts.Select(f => f.Words < 0 ? [] : columns.Narrow(f.Words))];
        var isLargest = facts.Any(f => f.Words >= 0 && !f.IsSmallest);
        var isOrdered = push.Improving >= 0 && counts[push.Improving] == 0;
        var first = columns.Frontier;
        var found = new CpuSpread[first.Count];
        workers.Each(found.Length, p =>
        {
            // What was so from the start does not have its value with it.
            var part = first[p].Waiting;
            var own = found[p] = new() { Found = NewLists() };
            for (var i = 0; i < part.Length; i += 2)
                if (part[i + 1] is var row)
                    own.Found[part[i]].Add(BestFirst.Entry(row, words[part[i]].Length == 0 ? 0 : (uint)words[part[i]][row]));
        });
        if (isOrdered && (workers.Count == 1 || found.Sum(f => f.Found.Sum(l => (long)l.Count)) <= ManyInOrder))
        {
            found = [new() { Found = ImproveInOrder(push, words, isLargest, found, isUnmarked) }];
            if (found[0].Found.All(f => f.Count == 0))
            {
                columns.Frontier = [];
                return;
            }
        }

        // Where a value only gets worse along a link, several cores need no rounds: whatever one does before its turn, it does again at most.
        if (isOrdered && workers.Count > 1 && BestTogether.Of(words, [.. facts.Select(f => counts[f.Rows])], isLargest, [.. facts.Select((_, f) => Joined(f))], workers) is { } together)
        {
            counts[push.Rounds]++;
            workers.Each(workers.Count, i =>
            {
                try
                {
                    kernel(columns, 0, 0, new("") { Spread = new() { IsUnmarked = isUnmarked, IsShared = true, Left = int.MaxValue, Order = together.Join(i) } });
                }
                catch
                {
                    together.Stop();
                    throw;
                }
            });
            columns.Frontier = [];
            return;
        }

        var choice = new BestFirst(facts.Length, (f, row) => words[f].Length == 0 ? 0 : (uint)words[f][row], isLargest, isOrdered, workers, workers.Bounds.BestFew);
        while (true)
        {
            var next = choice.Choose([.. facts.Select((_, f) => Joined(f))]);
            var all = new int[2 * next.Sum(rows => (long)rows.Length)];
            for (var (f, at) = (0, 0); f < next.Length; at += 2 * next[f++].Length)
            {
                var (rows, fact, begin) = (next[f], f, at);
                workers.For(rows.Length, (_, from, to) =>
                {
                    for (var i = from; i < to; i++) (all[begin + 2 * i], all[begin + 2 * i + 1]) = (fact, rows[i]);
                });
            }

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

        // What all cores found of one fact.
        long[] Joined(int fact)
        {
            var before = new long[found.Length];
            for (var i = 0; i < before.Length; i++) before[i] = found[i].Found[fact].Count;
            var joined = GC.AllocateUninitializedArray<long>((int)Workers.Accumulate(before));
            var parts = found;
            workers.In(joined.Length > (long)Share * Share).Each(parts.Length, i => parts[i].Found[fact].CopyTo(joined, (int)before[i]));
            return joined;
        }
    }

    /// <summary>From how many places on several cores are faster than one that goes in order.</summary>
    int ManyInOrder => workers.Bounds.OrderedFacts;

    /// <summary>
    /// The same on one core, which can go on with exactly the best that waits. So each row is gone on with once. It stops when so
    /// much waits that several cores are faster, although they do some of it more than once.
    /// </summary>
    /// <returns>What is left for them.</returns>
    List<long>[] ImproveInOrder(Push push, int[][] words, bool isLargest, IReadOnlyList<CpuSpread> first, bool isUnmarked)
    {
        var waiting = new MonotoneQueue(isLargest, words, workers.Count == 1 ? int.MaxValue : ManyInOrder);
        foreach (var part in first)
            for (var f = 0; f < words.Length; f++)
                foreach (var entry in part.Found[f]) waiting.Add(f, entry);
        program.Cpu[push.Kernel](columns, 0, 0, new("") { Spread = new() { IsUnmarked = isUnmarked, Left = int.MaxValue, Queue = waiting } });
        counts[push.Rounds] += waiting.Turns;
        return waiting.Rest(words.Length);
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
        workers.For(words, (part, from, to) => Compacting.Unpack(bits, from, to, index, (int)places[part], part + 1 < places.Length ? (int)places[part + 1] : counts[unpack.Kept]));
    }

    /// <summary>For the count of each command that adds up rows, how many more rows it made than it kept.</summary>
    readonly Dictionary<int, long> folded = [];

    void Execute(Produce produce)
    {
        var rows = columns.Going = counts[produce.Rows];
        if (produce.Into >= 0)
        {
            Claim(produce, rows);
            return;
        }

        MakeRows(produce.Kernel, rows, produce.Reads, produce.Made, produce.Writes, produce.Folds, produce.IsSet);
    }

    /// <summary>Runs a kernel that carries nothing from row to row and makes one list of rows, whichever command it belongs to.</summary>
    /// <param name="rowsMade">The count of what it makes.</param>
    void MakeRows(int number, int rows, int[] reads, int rowsMade, int[] writes, int folds, bool isSet)
    {
        // A row that meets long lists is much to do, so fewer rows are worth another core.
        var longest = reads.Max(read => (int?)lengths.GetValueOrDefault(read)) ?? 1;
        var shares = workers with { Grain = Math.Max(1, workers.Grain / Math.Max(1, longest)) };
        var parts = new CpuRows[shares.PartsOf(rows)];
        var (kernel, kinds) = (program.Cpu[number], Kinds(writes));
        if (parts.Length > 1 && rows >= 4L * workers.Bounds.TurnRows && folds == 0 && !isSet)
        {
            var size = Math.Max(1, workers.Bounds.TurnRows / Math.Max(1, longest));
            MakeInTurn(kernel, rows, size, [kinds], [0], most: rows, (from, to, mine) => Run(kernel, from, to, mine[0]), (_, count, made) =>
            {
                counts[rowsMade] = count;
                folded[rowsMade] = 0;
                for (var c = 0; c < made.Length; c++) columns[writes[c]] = made[c];
            });
            return;
        }

        // Where rows are folded, each part has a table and leaves a row for each of its keys, so there are no more of them than cores.
        var many = folds != 0 ? Math.Min(parts.Length, workers.Count) : parts.Length;
        var room = arrays.RoomFor(kernel, 0, rows) / many;
        var seen = folds != 0 && workers.Count > 1 && many > 1 ? new SeenTogether(rows, workers) : null;
        // Rows that are put together say nothing by their order.
        var order = columns.Order = folds != 0 ? OrderFor(kernel, kinds, rows) : null;
        CpuRows Empty(int all) =>
            new(kinds, arrays, folds != 0 ? CpuRows.FoldingRoom : room) { IsShared = many > 1, IsSet = isSet, Folds = folds, Expected = folds != 0 ? room : 0, All = all, LookTwice = workers.Bounds.LookTwiceRows, Seen = seen };
        if (folds != 0)
        {
            parts = shares.Share(rows, Math.Max(1, workers.Bounds.TurnRows / Math.Max(1, longest)), () => Empty(rows / many), (made, from, to) => Run(kernel, from, to, made), made =>
            {
                if (made.Folds != 0) made.FoldRest();
            });
        }
        else
        {
            shares.For(rows, (part, from, to) => Run(kernel, from, to, parts[part] = Empty(to - from)));
        }

        columns.Order = null;
        if (order is not null) Return(order);
        var total = 0L;
        foreach (var part in parts) total += part.Count;
        arrays.Learn(kernel, 0, rows, total);
        if (folds != 0) parts = CpuRows.Together(parts, workers);
        var together = 0L;
        foreach (var part in parts) together += part.Folded;
        folded[rowsMade] = together;
        Collect(parts, rowsMade, writes);
    }

    /// <summary>
    /// The rows with the same list one after another, for a kernel that keeps a list for each row and marks what is in it, or null if they are so already or it keeps none. What is
    /// marked then stays, and so does what other lists were found to have in common with it.
    /// </summary>
    int[]? OrderFor(CpuKernel kernel, string kinds, int rows)
    {
        if (rows < workers.Bounds.TogetherRows) return null;
        var asked = columns.Grouping = new();
        try
        {
            kernel(columns, 0, 0, new(kinds, null, 0));
            if (!asked.IsAsked) return null;
            var places = asked.Places = Narrow(rows);
            var (most, isApart) = (new int[workers.PartsOf(rows)], 0);
            workers.For(rows, (part, from, to) => kernel(columns, from, to, null!));
            workers.For(rows, (part, from, to) =>
            {
                most[part] = places[from];
                for (var i = from; i < to; i++)
                {
                    most[part] = Math.Max(most[part], places[i]);
                    if (i > 0 && places[i] < places[i - 1]) isApart = 1;
                }
            });
            int[]? order = null;
            if (isApart != 0)
            {
                var starts = Narrow(most.Max() + 2);
                order = Lists.Make(new ByColumn(places, null), rows, most.Max() + 1, starts, Narrow, workers, arrays);
                Return(starts);
            }

            Return(places);
            return order;
        }
        finally
        {
            columns.Grouping = null;
        }
    }

    /// <summary>Makes rows that are facts, which their table takes as they come.</summary>
    void Claim(Produce produce, int rows)
    {
        var table = (Grown)columns.Grown[produce.Into];
        // Here the kernel does what a merge does with candidates too. Where a row made many of them the last time, fewer rows are worth another core.
        var kernel = program.Cpu[produce.Kernel];
        var shares = workers with { Grain = Math.Max(1, workers.Grain / table.FanOf(kernel)) };
        var parts = shares.PartsOf(rows);
        table.BeginClaims(program.Cpu[produce.Words], parts);
        var made = new long[parts];
        shares.For(rows, (part, from, to) =>
        {
            if (from == to) return;
            var claimer = table.ClaimerOf(part);
            var into = new CpuRows(claimer);
            kernel(columns, from, to, into);
            made[part] = claimer.End(into);
        });
        table.Learn(kernel, rows, made.Sum());
        counts[produce.Made] = (int)Math.Min(made.Sum(), int.MaxValue);
    }

    /// <summary>Puts the rows that several cores made one after another.</summary>
    void Collect(CpuRows[] parts, int count, int[] writes)
    {
        // Parts without rows have nothing to put anywhere, and what one part made is the result as it is.
        if (parts.Length > 1 && parts.Count(p => p.Count > 0) <= 1)
        {
            var only = parts.FirstOrDefault(p => p.Count > 0) ?? parts[0];
            foreach (var part in parts)
                if (part != only)
                    foreach (var column in part.Columns) arrays.Return(column);
            parts = [only];
        }

        if (parts.Length == 1)
        {
            counts[count] = parts[0].Count;
            for (var i = 0; i < writes.Length; i++) Hold(columns[writes[i]] = parts[0].Columns[i], (long)parts[0].Count * (schedule.Columns[writes[i]] == 'w' ? 8 : 4));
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

        if (made < workers.Bounds.CopiedByCoresRows)
            for (var part = 0; part < parts.Length; part++) Copy(part);
        else
            workers.Each(parts.Length, Copy);
    }

    void Execute(Settle settle)
    {
        const int Nothing = -1;
        var (rows, places, keys) = (counts[settle.Rows], counts[settle.KeyRows], columns.Narrow(settle.From[0]));
        var falls = new bool[workers.PartsOf(rows)];
        workers.For(rows, (part, from, to) => falls[part] = !Sorting.IsRising(keys.AsSpan(Math.Max(from - 1, 0), to - Math.Max(from - 1, 0))));
        var isInOrder = !falls.Contains(true);
        var index = settle.Index >= 0 ? NewNarrow(settle.Index, places) : isInOrder ? [] : Narrow(places);
        if (index.Length > 0) workers.For(places, (_, from, to) => index.AsSpan(from, to - from).Fill(Nothing));
        if (isInOrder)
        {
            counts[settle.Made] = rows;
            for (var c = 0; c < settle.From.Length; c++) (columns[settle.To[c]], columns[settle.From[c]]) = (columns[settle.From[c]], null);
            if (index.Length > 0)
                workers.For(rows, (_, from, to) =>
                {
                    for (var i = from; i < to; i++) index[keys[i]] = i;
                });
            return;
        }

        var isShared = falls.Length > 1;
        var isBroken = false;
        Array[] words = [.. settle.Words.Select(w => columns[w]!)];
        workers.For(rows, (_, from, to) =>
        {
            for (var i = from; i < to; i++)
            {
                ref var place = ref index[keys[i]];
                for (var held = Volatile.Read(ref place); held == Nothing || IsBetter(held, i);)
                {
                    if (!isShared)
                    {
                        place = i;
                        break;
                    }

                    var now = Interlocked.CompareExchange(ref place, i, held);
                    if (now == held) break;
                    held = now;
                }
            }
        });
        if (isBroken) throw new RunStopped(RunStatus.Defect, settle.Problem);
        var before = new long[workers.PartsOf(places)];
        workers.For(places, (part, from, to) =>
        {
            var count = 0;
            for (var i = from; i < to; i++) count += index[i] == Nothing ? 0 : 1;
            before[part] = count;
        });
        var made = counts[settle.Made] = (int)Workers.Accumulate(before);
        var order = Narrow(made);
        workers.For(places, (part, from, to) =>
        {
            var at = (int)before[part];
            for (var i = from; i < to; i++)
            {
                if (index[i] == Nothing) continue;
                order[at] = index[i];
                index[i] = at++;
            }
        });
        for (var c = 0; c < settle.To.Length; c++) CopyRows(settle.From[c], settle.To[c], order, made);
        Return(order);
        if (settle.Index < 0) Return(index);

        bool IsBetter(int held, int row)
        {
            foreach (var word in words)
            {
                var order = word is long[] wide ? wide[row].CompareTo(wide[held]) : ((uint)((int[])word)[row]).CompareTo((uint)((int[])word)[held]);
                if (order == 0) continue;
                if (settle.Combine != GrownCombine.Only) return order > 0 == (settle.Combine == GrownCombine.Largest);
                Volatile.Write(ref isBroken, true);
                return false;
            }

            return false;
        }
    }

    /// <summary>
    /// Every core climbs from its rows to the first one above that is done, and comes back. Cores that begin at different places divide a long chain by that:
    /// whoever began nearest to its root is back first, and is met by the next one. If they all meet nobody, they take as long as one alone.
    /// </summary>
    void Execute(Climb climb)
    {
        var rows = counts[climb.Rows];
        foreach (var column in climb.Writes) New(column, rows);
        NewCleared(climb.Done, rows);
        var kernel = program.Cpu[climb.Kernel];
        counts[climb.Loops] = 0;

        // If every row comes after its parent, or every one before it, one core that goes over them in order needs no way back.
        if (workers.PartsOf(rows) == 1 && DirectionOf(climb.Link, rows) is var direction and not 0)
        {
            kernel(columns, 0, rows, new("") { Direction = -direction });
            return;
        }

        // All that cores remember together is no more than a column of the rows, however long their ways are. One core alone remembers its whole way.
        var remembered = Math.Max(workers.Bounds.ClimbRemembered, rows / workers.Count);
        var loops = 0;
        workers.For(rows, (_, from, to) =>
        {
            var result = new CpuRows("") { Remembered = remembered };
            kernel(columns, from, to, result);
            if (result.Count > 0) Volatile.Write(ref loops, 1);
        });
        counts[climb.Loops] = loops;
        workers.For(rows, (_, from, to) => kernel(columns, from, to, new("") { IsLast = true }));
    }

    /// <summary>
    /// Which way to go over rows once to see children before their parents, or zero if there is no such way.
    /// </summary>
    int DirectionOf(int links, int rows)
    {
        const int Look = 4096;
        var link = columns.Narrow(links);
        var (isBefore, isAfter) = (true, true);
        workers.For(rows, (_, from, to) =>
        {
            for (var at = from; at < to && (Volatile.Read(ref isBefore) || Volatile.Read(ref isAfter)); at += Look)
            {
                var (i, end) = (at, Math.Min(at + Look, to));
                var (areBefore, areAfter) = (true, true);
                if (i <= end - Vector<int>.Count)
                {
                    var (before, after) = (Vector<int>.AllBitsSet, Vector<int>.AllBitsSet);
                    for (; i <= end - Vector<int>.Count; i += Vector<int>.Count)
                    {
                        var (own, those) = (Vector.CreateSequence(i, 1), new Vector<int>(link, i));
                        before &= Vector.LessThan(those, own);
                        after &= Vector.LessThan(those, Vector<int>.Zero) | Vector.GreaterThan(those, own);
                    }

                    (areBefore, areAfter) = (before == Vector<int>.AllBitsSet, after == Vector<int>.AllBitsSet);
                }

                for (; i < end; i++)
                {
                    areBefore &= link[i] < i;
                    areAfter &= link[i] < 0 || link[i] > i;
                }

                if (!areBefore) Volatile.Write(ref isBefore, false);
                if (!areAfter) Volatile.Write(ref isAfter, false);
            }
        });
        return isBefore ? -1 : isAfter ? 1 : 0;
    }

    void Execute(Rise rise)
    {
        var rows = counts[rise.Rows];
        if (rows > Rising.MostRows) throw new RunStopped(RunStatus.NeedsMoreRoom, $"A tree has {rows} rows, and one of more than {Rising.MostRows} cannot be solved from its leaves.");
        var (link, words) = (columns.Narrow(rise.Link), NewNarrow(rise.Words, rows));
        foreach (var column in rise.Writes) New(column, rows);
        var kernel = program.Cpu[rise.Kernel];
        counts[rise.Loops] = 0;

        // One core that goes over the rows in order needs one look for each. Several that climb need more of them, and have to agree on every parent.
        if (DirectionOf(rise.Link, rows) is var direction and not 0)
        {
            workers.For(rows, (_, from, to) => Array.Fill(words, rise.Start, from, to - from));
            kernel(columns, 0, rows, new("") { Direction = direction });
            return;
        }

        workers.For(rows, (_, from, to) => kernel(columns, from, to, new("") { IsFirst = true }));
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
        workers.For(rows, (_, from, to) => kernel(columns, from, to, new("") { IsLast = true }));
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

        // Every row gets the name of the walk that came to it, which is the row where that began, plus one. A walk that comes to its own name has gone in a
        // circle. If two walks come to a row at once, both go on, until one sees a name of the other. A circle that several walks share has at least one that
        // ended at the name of a walk still on its way, namely the first of them to end. So only from such ends it is looked where walks lead.
        const int Root = -1, Passed = -2, Apart = 16;
        var parts = workers.PartsOf(rows);
        var ends = parts > 1 ? Narrow(rows) : [];
        var now = new int[parts * Apart];
        var hasLoop = false;
        var open = new List<int>();
        workers.For(rows, (_, begin, end) => Array.Clear(marks, begin, end - begin));
        workers.For(rows, (part, begin, end) =>
        {
            for (var i = begin; i < end; i++)
            {
                if (from[i] == 0 || Volatile.Read(ref marks[i]) != 0) continue;
                Volatile.Write(ref now[part * Apart], i + 1);
                var (row, met) = (i, 0);
                for (; row >= 0 && (met = Volatile.Read(ref marks[row])) == 0; row = link[row]) Volatile.Write(ref marks[row], i + 1);
                if (row >= 0 && met == i + 1) Volatile.Write(ref hasLoop, true);
                if (parts == 1) continue;
                ends[i] = row < 0 ? Root : met - 1;
                if (row >= 0 && (met <= begin || met > end) && Volatile.Read(ref now[(int)(((long)met * parts - 1) / rows) * Apart]) == met)
                    lock (open) open.Add(i);
            }

            Volatile.Write(ref now[part * Apart], 0);
        });
        foreach (var first in open)
        {
            if (hasLoop) break;
            var at = first;
            while (at >= 0 && ends[at] >= 0) (at, ends[at]) = (ends[at], Passed - first);
            hasLoop = at >= 0 && ends[at] == Passed - first;
        }

        counts[walk.Loops] = hasLoop ? 1 : 0;
        workers.For(rows, (_, begin, end) =>
        {
            var i = begin;
            for (; i <= end - Vector<int>.Count; i += Vector<int>.Count) Vector.Min(new Vector<int>(marks, i), Vector<int>.One).CopyTo(marks, i);
            for (; i < end; i++) marks[i] = Math.Min(marks[i], 1);
        });
        if (parts > 1) Return(ends);
    }

    void Execute(Along along)
    {
        var rows = columns.Going = counts[along.Rows];
        if (along is { Measure: < 0, Class: < 0, Totals: 0, States: [[]], Results: [{ Every: < 0, Bytes: < 0 } only] })
        {
            MakeRows(along.Kernel, rows, along.Reads, only.Rows, only.Columns, only.Folds, isSet: false);
            return;
        }

        // The results are gone through once for all that is asked of them, because a pass over few rows takes hardly longer than that.
        var (isCarried, isFolded, isWritten, isListed) = (along.Measure >= 0 || along.Class >= 0 || along.Totals != 0 || along.States is not [[]], false, false, false);
        foreach (var result in along.Results) (isFolded, isWritten, isListed) = (isFolded | result.Folds != 0, isWritten | result.Bytes >= 0, isListed | (result.Every < 0 && result.Bytes < 0));

        // Where rows are only added up, each part leaves a row for each of its keys, so there are no more parts than cores. What they take is evened out as they go: with parts that nobody
        // shares, one for each core took 39 ms and not 23 where keys repeat in the second half of the rows only.
        var isShared = !isCarried && isFolded && !isWritten;
        var sharing = isShared ? workers with { Grain = Math.Max(workers.Grain, rows / workers.Count + 1) } : workers;
        var parts = sharing.PartsOf(rows);
        if (along.Class < 0 && along.Measure >= 0 && parts > 1 && !PaysToDivide(along, rows, parts)) parts = 1;
        var dividing = sharing.In(parts > 1);
        var starts = new long[parts][];
        starts[0] = new long[along.States[0].Length + along.Totals];
        var kernel = program.Cpu[along.Kernel];
        foreach (var result in along.Results)
        {
            if (result.Every < 0) continue;
            counts[result.Rows] = counts[result.Every];
            if (result.IsNumbered) MakeNumbers(result.Columns[0], counts[result.Every]);
            foreach (var column in result.Columns.AsSpan(result.IsNumbered ? 1 : 0)) New(column, counts[result.Every]);
        }

        // Where nothing is carried and every row has every result, there is nothing to put together.
        if (!isCarried && !isWritten && !isListed)
        {
            var told = new CpuRows("") { IsShared = parts > 1 };
            dividing.For(rows, (_, from, to) => Run(kernel, from, to, told));
            return;
        }

        if (parts > 1 && rows >= 4L * workers.Bounds.TurnRows && !isCarried && !isWritten && !isFolded)
        {
            MakeInTurn(along, kernel, rows);
            return;
        }

        // What a part makes before the state is known whatever came before it, and what it makes from there on. Without totals nothing of
        // the second depends on the parts before, so it is made as soon as the state is known, and no row is gone over twice from there on. Where nothing
        // is carried there is only the first.
        var halves = along.Measure >= 0 || along.Class >= 0 ? 2 : 1;
        var made = new CpuRows[halves * parts];
        var known = new int[parts];
        for (var part = 0; part < parts; part++) known[part] = Workers.FirstOf(part + 1, parts, rows);
        CpuRows Some(long[] carried, bool isEmpty = false) => new("")
        {
            Carried = carried,
            IsShared = parts > 1,
            Results = [.. along.Results.Select((r, i) => r.Bytes < 0 && r.Every < 0 ? Room(r, i, isEmpty) : null!)],
            Written = isWritten ? [.. along.Results.Select(r => r.Bytes < 0 ? null! : new CpuBytes())] : [],
        };
        // Rows that are only added up keep a few of each key in a small table, as those of Produce do.
        var seen = new SeenTogether?[along.Results.Length];
        if (workers.Count > 1 && parts > 1)
            for (var i = 0; i < seen.Length; i++)
                if (along.Results[i].Folds != 0) seen[i] = new(rows, workers);
        CpuRows Room(AlongResult result, int i, bool isEmpty)
        {
            var room = isEmpty ? 0 : arrays.RoomFor(kernel, i, rows) / parts;
            return new(Kinds(result.Columns), arrays, isEmpty || result.Folds == 0 ? room : CpuRows.FoldingRoom) { Folds = result.Folds, Expected = result.Folds == 0 ? 0 : room, All = rows / parts, Seen = seen[i] };
        }
        void Go(int from, int to, CpuRows into)
        {
            Run(kernel, from, to, into);
            foreach (var result in into.Results)
                if (result is { Folds: not 0 }) result.FoldRest();
        }
        if (along.Class >= 0 && along.Totals == 0 && rows >= workers.Bounds.NearRows)
        {
            Tabulate(along, rows, (part, half, from, to) => Run(kernel, from, to, made[2 * part + half] ??= Some([])));
            for (var i = 0; i < made.Length; i++)
            {
                made[i] ??= Some([], true);
                foreach (var result in made[i].Results)
                    if (result is { Folds: not 0 }) result.FoldRest();
            }
        }
        else if (along.Class >= 0) Tabulate(along, rows, null);
        else if (along.Measure >= 0 && parts > 1)
            Measure(along, rows, starts, along.Totals > 0 ? null : (part, from, to, state) =>
            {
                Go(from, to, made[2 * part + 1] = Some(state));
                known[part] = from;
            });
        if (isShared) made = sharing.Share(rows, workers.Bounds.TurnRows, () => Some([]), (into, from, to) => Run(kernel, from, to, into), into =>
        {
            foreach (var result in into.Results)
                if (result is { Folds: not 0 }) result.FoldRest();
        });
        else if (made[0] is null) dividing.For(rows, (part, from, to) =>
        {
            Go(from, known[part], made[halves * part] = Some(starts[part] ?? []));
            if (halves > 1) made[2 * part + 1] ??= Some([], true);
        });
        for (var i = 0; i < along.Results.Length; i++)
        {
            var (result, at) = (along.Results[i], i);
            if (result.Every >= 0) continue;
            if (result.Bytes < 0)
            {
                var given = new CpuRows[made.Length];
                var all = 0L;
                for (var m = 0; m < made.Length; m++) all += (given[m] = made[m].Results[at]).Count;
                arrays.Learn(kernel, i, rows, all);
                if (result.Folds != 0)
                {
                    given = CpuRows.Together(given, workers);
                    folded[result.Rows] = given.Sum(r => r.Folded);
                }

                Collect(given, result.Rows, result.Columns);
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

    /// <summary>
    /// Makes rows that several cores put where they belong as they come. A core makes those of a block, which stay in its own cache. As soon as those of all blocks before are counted it is known where they
    /// begin, and then they are moved there. So what is made goes through the memory once, which is what many rows take longest for, and no pass counts them first. Graphics cards do the same, tile by
    /// tile. No core waits for a block that takes long: it goes on with others, and whoever finds that rows have their place moves them.
    /// </summary>
    /// <param name="size">How many rows a block has.</param>
    /// <param name="kinds">The columns of each result.</param>
    /// <param name="which">The numbers by which the kernel's results are known.</param>
    /// <param name="most">At how many there is room for as many rows of each result, where no run before has said how many they are.</param>
    /// <param name="run">Makes the rows of a block, from one row to another.</param>
    /// <param name="give">Takes how many rows of a result there are, and its columns, which may be longer.</param>
    void MakeInTurn(CpuKernel kernel, int rows, int size, string[] kinds, int[] which, int most, Action<int, int, CpuRows[]> run, Action<int, int, Array[]> give)
    {
        var room = which.Select(r => arrays.RoomFor(kernel, r, rows) is > 0 and var known ? known : most).ToArray();
        // How much of this is used is known, and counted, once all rows are there.
        var whole = kinds.Select((of, r) => of.Select(kind => kind == 'w' ? (Array)arrays.Rent<long>(room[r]) : arrays.Rent<int>(room[r])).ToArray()).ToArray();
        var made = new long[kinds.Length];
        var blocks = (int)(((long)rows + size - 1) / size);
        var (next, turn, isLate, isStopped) = (0, 0, false, false);
        // What each block made, until it has its place. From the first one on that finds no room, all keep it to the end.
        var done = new CpuRows[blocks][];
        var late = new List<(long[] Begins, CpuRows[] Rows)>();
        var placed = new System.Collections.Concurrent.ConcurrentQueue<(long[] Begins, CpuRows[] Rows)>();
        var idle = new System.Collections.Concurrent.ConcurrentBag<CpuRows[]>();
        workers.Each(workers.Count, _ =>
        {
            try
            {
                Work();
            }
            catch
            {
                // Nobody waits for the block that this one had.
                Volatile.Write(ref isStopped, true);
                throw;
            }
        });

        void Work()
        {
            for (int block; !Volatile.Read(ref isStopped) && (block = Interlocked.Increment(ref next) - 1) < blocks;)
            {
                if (!idle.TryTake(out var mine)) mine = [.. kinds.Select(of => new CpuRows(of, arrays, size + Vector<int>.Count) { IsShared = true })];
                run(block * size, (int)Math.Min((block + 1L) * size, rows), mine);
                lock (done)
                {
                    done[block] = mine;
                    for (; turn < blocks && done[turn] is { } first; turn++)
                    {
                        var begins = (long[])made.Clone();
                        for (var r = 0; r < made.Length; r++) isLate |= (made[r] += first[r].Count) > room[r];
                        if (isLate) late.Add((begins, first));
                        else placed.Enqueue((begins, first));
                    }
                }

                MovePlaced();
            }

            // The last rows have their places when the last block is done, and then all cores move them.
            for (var spin = new SpinWait(); Volatile.Read(ref turn) < blocks && !Volatile.Read(ref isLate) && !Volatile.Read(ref isStopped);)
            {
                spin.SpinOnce(sleep1Threshold: -1);
                MovePlaced();
            }

            MovePlaced();
        }

        foreach (var one in idle)
            foreach (var part in one) part.GiveBack();
        for (var r = 0; r < kinds.Length; r++)
        {
            arrays.Learn(kernel, which[r], rows, made[r]);
            var count = Rows(made[r], kinds[r].Sum(k => k == 'w' ? 8 : 4));
            if (late.Count > 0)
            {
                Array[] more = [.. kinds[r].Select(kind => kind == 'w' ? (Array)Wide(count) : Narrow(count))];
                for (var c = 0; c < more.Length; c++)
                {
                    Array.Copy(whole[r][c], more[c], late[0].Begins[r]);
                    arrays.Return(whole[r][c]);
                }

                workers.Each(late.Count, i => Move(late[i].Rows[r], more, late[i].Begins[r]));
                whole[r] = more;
                foreach (var (_, rowsOfBlock) in late) rowsOfBlock[r].GiveBack();
            }
            else
            {
                for (var c = 0; c < whole[r].Length; c++) Hold(whole[r][c], (long)count * (kinds[r][c] == 'w' ? 8 : 4));
            }

            give(r, count, whole[r]);
        }

        void MovePlaced()
        {
            while (placed.TryDequeue(out var one))
            {
                for (var r = 0; r < kinds.Length; r++)
                {
                    Move(one.Rows[r], whole[r], one.Begins[r]);
                    one.Rows[r].Count = 0;
                }

                idle.Add(one.Rows);
            }
        }

        static void Move(CpuRows from, Array[] to, long at)
        {
            for (var c = 0; c < to.Length; c++) Array.Copy(from.Columns[c], 0, to[c], at, from.Count);
        }
    }

    void MakeInTurn(Along along, CpuKernel kernel, int rows)
    {
        int[] which = [.. along.Results.Index().Where(r => r.Item.Every < 0).Select(r => r.Index)];
        MakeInTurn(kernel, rows, workers.Bounds.TurnRows, [.. which.Select(r => Kinds(along.Results[r].Columns))], which, most: rows, (from, to, mine) =>
        {
            var results = new CpuRows[along.Results.Length];
            for (var r = 0; r < which.Length; r++) results[which[r]] = mine[r];
            Run(kernel, from, to, new("") { Carried = [], IsShared = true, Results = results });
        }, (r, count, made) =>
        {
            counts[along.Results[which[r]].Rows] = count;
            for (var c = 0; c < made.Length; c++) columns[along.Results[which[r]].Columns[c]] = made[c];
        });
    }

    /// <summary>
    /// Writes the state before each row into a column, for a state that a table finds. The table is filled by the kernel that finds what
    /// rows do to what is carried, over a column that has every byte once. On several cores each part is gone over from every state at once,
    /// and writes from where they have all met. What is left of it is written once the parts before it say where it begins.
    /// </summary>
    /// <param name="finish">
    /// What goes over rows whose states are known, for so many rows that a part of them does not stay near: it is given the number of the part, whether these are its last rows, and which
    /// they are. Then a few rows at a time are classified, get their states and are finished, before the next. Null if whoever asks does that after all of it.
    /// </param>
    void Tabulate(Along along, int rows, Action<int, int, int, int>? finish)
    {
        var kernel = program.Cpu[along.Measure];
        var states = along.States.Length;
        var size = along.States[0].Length;
        var every = new byte[257];
        for (var i = 0; i < 256; i++) every[i + 1] = (byte)i;

        // The classes of rows are the bytes of a column, or a kernel says them. The table is filled from a row of each class that there is. Only
        // where many rows have a column of bytes is it filled from one that has every byte once, which is less than to look at all rows.
        var bytes = columns[along.Class] as byte[];
        int[] of;
        if ((along.Classify >= 0 && finish is null) || rows < workers.Bounds.NearRows)
        {
            var classify = along.Classify >= 0 ? program.Cpu[along.Classify] : null;
            var classes = classify is null ? bytes! : bytes = Column(along.Class)!;
            var found = new int[workers.PartsOf(rows)][];
            workers.For(rows, (part, from, to) =>
            {
                // What is written is read again while it is near.
                var mine = found[part] = Machine.NoRows();
                for (var begin = from; begin < to; begin += Machine.Block)
                {
                    var end = Math.Min(begin + Machine.Block, to);
                    classify?.Invoke(columns, begin, end, new("") { Carried = [] });
                    Machine.FindRows(classes, begin, end, mine);
                }
            });

            // The first row is only taken for its class if there is no other: the kernel gives it the start, whatever it is told that it was given.
            // The table then says what that becomes, which is all that is looked up.
            of = Machine.NoRows();
            foreach (var other in found)
                for (var i = 0; i < of.Length; i++)
                    if (of[i] <= 0 && other[i] >= 0) of[i] = other[i];
        }
        else if (along.Classify >= 0)
        {
            of = [];
            bytes = Column(along.Class)!;
        }
        else
        {
            of = [.. Enumerable.Range(1, 256)];
            columns[along.Class] = every;
        }

        var before = Column(along.Before)!;
        var after = Column(along.After);
        var carried = new long[size + along.Totals];

        var one = new CpuRows("") { Carried = carried };
        var classesFound = 0;
        foreach (var row in of)
            if (row >= 0) classesFound++;

        // Each number of the table takes as long to find as going on by one row.
        if (rows <= states * classesFound && finish is null)
        {
            kernel(columns, 0, 0, one);
            for (var row = 0; row < rows; row++)
            {
                before[row] = (byte)carried[0];
                kernel(columns, row, row + 1, one);
                if (after is not null) after[row] = (byte)carried[0];
            }

            return;
        }

        var machine = New();
        for (var byteRead = 0; byteRead < of.Length; byteRead++)
            if (of[byteRead] >= 0) Learn(machine, byteRead, of[byteRead], one);

        // The kernel says what the first row is given.
        kernel(columns, 0, 0, one);
        var start = (byte)Number(carried);
        columns[along.Class] = bytes;

        var parts = workers.PartsOf(rows);
        var (ends, written) = (new byte[parts][], new int[parts]);
        if (finish is not null)
        {
            Near();
            return;
        }

        workers.For(rows, (part, from, to) => written[part] = machine.Run(bytes!, before, after, from, to, part == 0 ? start : -1, ends[part] = new byte[Machine.Most]));
        var starts = new byte[parts];
        for (var part = 1; part < parts; part++) starts[part] = ends[part - 1][part == 1 ? 0 : starts[part - 1]];
        workers.For(rows, (part, from, _) =>
        {
            if (part > 0) machine.Write(bytes!, before, after, from, written[part], starts[part]);
        });

        Machine New()
        {
            var made = new Machine(states);
            for (var state = 0; state < states; state++) made.Values[state] = (byte)along.States[state][0];
            return made;
        }

        // Finds what follows each state after a row of a class.
        void Learn(Machine into, int byteRead, int row, CpuRows by)
        {
            for (var state = 0; state < states; state++)
            {
                along.States[state].CopyTo(by.Carried, 0);
                kernel(columns, row, row + 1, by);
                into.Set(byteRead, state, (byte)Math.Max(Number(by.Carried), 0));
            }
        }

        // Everything is done with a few rows before the next. Each part has a table of its own then, and learns a class when it meets it.
        void Near()
        {
            // Each few cost three calls, and what they have stays in a core's second cache.
            const int Some = 1 << 14;
            var classify = along.Classify >= 0 ? program.Cpu[along.Classify] : null;
            var machines = new Machine[parts];
            workers.For(rows, (part, from, to) =>
            {
                var own = machines[part] = classify is null ? machine : New();
                var by = new CpuRows("") { Carried = new long[size + along.Totals] };
                var (met, learned) = (Machine.NoRows(), Machine.NoRows());
                var at = part == 0 ? start : -1;
                own.Begin(ends[part] = new byte[Machine.Most], at);
                written[part] = to;
                for (var begin = from; begin < to; begin += Some)
                {
                    var end = Math.Min(begin + Some, to);
                    if (classify is not null)
                    {
                        classify(columns, begin, end, new("") { Carried = [] });
                        Machine.FindRows(bytes!, begin, end, met);

                        // What the first row of all said of its class was only right for the start, so that is learned again from another one.
                        for (var i = 0; i < met.Length; i++)
                            if (met[i] != learned[i]) Learn(own, i, learned[i] = met[i], by);
                    }

                    if (at < 0 && own.IsOne(ends[part])) at = ends[part][0];
                    if (at < 0)
                    {
                        own.Follow(bytes!, begin, end, ends[part]);
                        continue;
                    }

                    written[part] = Math.Min(written[part], begin);
                    at = own.Write(bytes!, before, after, begin, end, (byte)at);
                    finish!(part, 1, begin, end);
                }

                if (at >= 0) own.Begin(ends[part], at);
            });
            var starts = new byte[parts];
            for (var part = 1; part < parts; part++) starts[part] = ends[part - 1][part == 1 ? 0 : starts[part - 1]];
            workers.For(rows, (part, from, _) =>
            {
                if (part == 0) return;
                for (var (begin, at) = (from, starts[part]); begin < written[part]; begin += Some)
                {
                    var end = Math.Min(begin + Some, written[part]);
                    at = machines[part].Write(bytes!, before, after, begin, end, at);
                    finish!(part, 0, begin, end);
                }
            });
        }

        byte[]? Column(int column)
        {
            if (column < 0) return null;
            Charge(rows);
            var made = arrays.Rent<byte>(rows);
            asked[made] = rows;
            columns[column] = made;
            return made;
        }

        int Number(long[] state) => Array.FindIndex(along.States, s => s.AsSpan().SequenceEqual(state.AsSpan(0, size)));
    }

    protected string Kinds(int[] of) => string.Create(of.Length, (of, schedule.Columns), static (kinds, from) =>
    {
        for (var i = 0; i < kinds.Length; i++) kinds[i] = from.Columns[from.of[i]];
    });

    /// <summary>How many rows are gone over from every state to see whether states meet.</summary>
    const int SampledRows = 2048;

    /// <summary>With fewer rows, dividing them costs little whatever the states do.</summary>
    const int FewRows = 1 << 16;

    /// <summary>
    /// A part that does not know what is carried to it is gone over once from each state that it could be, and states that have become the
    /// same are followed once. Where more than half as many states as there are cores stay apart, that is more work for each core than one core
    /// has with all rows, so it goes over them alone. Whether they do is seen on the first rows of the second part.
    /// </summary>
    bool PaysToDivide(Along along, int rows, int parts)
    {
        var states = along.States.Length;
        if (rows < FewRows || 2 * states <= workers.Count) return true;
        var (kernel, size) = (program.Cpu[along.Measure], along.States[0].Length);
        var from = Workers.FirstOf(1, parts, rows);
        var left = along.States.Select(s => (long[])[.. s, .. new long[along.Totals]]).ToList();
        foreach (var carried in left) kernel(columns, from, Math.Min(rows, from + SampledRows), new("") { Carried = carried });
        return 2 * left.DistinctBy(c => string.Join(' ', c.Take(size))).Count() <= workers.Count;
    }

    /// <summary>
    /// Finds what is carried to each part. Each part is solved for every state that could reach it. States that have led to the
    /// same one are followed once, and once all have, there is only one to follow.
    /// </summary>
    void Measure(Along along, int rows, long[][] starts, Action<int, int, int, long[]>? finish)
    {
        var kernel = program.Cpu[along.Measure];
        var size = along.States[0].Length;
        var maps = new long[starts.Length][][];
        workers.For(rows, (part, from, to) =>
        {
            // The first part begins with the start itself, and nothing follows the last.
            if (part == starts.Length - 1 && finish is null) return;
            // What is followed, and for each state that the part could begin with which of these it has become, and how much less or more has been
            // counted from it than from the state that it met.
            var all = part == 0 ? [starts[0].ToArray()] : along.States.Select(s => (long[])[.. s, .. new long[along.Totals]]).ToList();
            var which = Enumerable.Range(0, all.Count).ToArray();
            var besides = which.Select(_ => new long[along.Totals]).ToArray();
            var given = all.Count;
            for (var step = 256; from < to; step *= 2)
            {
                if (all.Count == 1)
                {
                    // Everything that differs from here on is how much there was before.
                    var one = (long[])[.. all[0].Take(size), .. new long[along.Totals]];
                    if (finish is null) kernel(columns, from, to, new("") { Carried = one });
                    else finish(part, from, to, one);
                    one.AsSpan(0, size).CopyTo(all[0]);
                    for (var t = size; t < one.Length; t++) all[0][t] = unchecked(all[0][t] + one[t]);
                    break;
                }

                var end = Math.Min(to, from + step);
                foreach (var carried in all) kernel(columns, from, end, new("") { Carried = carried });
                from = end;
                for (var i = all.Count - 1; i > 0; i--)
                {
                    var met = all.FindIndex(0, i, other => other.AsSpan(0, size).SequenceEqual(all[i].AsSpan(0, size)));
                    if (met < 0) continue;
                    for (var s = 0; s < given; s++)
                        if (which[s] == i)
                        {
                            which[s] = met;
                            for (var t = 0; t < along.Totals; t++) besides[s][t] = unchecked(besides[s][t] + all[i][size + t] - all[met][size + t]);
                        }
                        else if (which[s] > i) which[s]--;

                    all.RemoveAt(i);
                }
            }

            maps[part] = [.. Enumerable.Range(0, given).Select(s => (long[])[.. all[which[s]].Take(size), .. Enumerable.Range(0, along.Totals).Select(t => unchecked(all[which[s]][size + t] + besides[s][t]))])];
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

        // In most rounds of a loop nothing is new.
        if (columns[chain.Heads] is not null && rows == before) return;

        // Arrays that were asked for with the same length may differ, because each may be one that was used before.
        var least = -1;
        if (columns[chain.Heads] is not null)
        {
            least = columns.Narrow(chain.Next).Length;
            foreach (var word in chain.Words) least = Math.Min(least, columns.Narrow(word).Length);
        }

        if (rows > least)
        {
            var room = Math.Max(rows, 2 * least);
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
            Run(kernel, before + from, before + to, null!);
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
        // There is always one place, even if it is empty.
        var (rows, places) = (counts[gather.Rows], Math.Max(counts[gather.Places], 1));
        var (keys, starts) = (columns.Narrow(gather.Key), NewNarrow(gather.Start, places + 1));
        var values = gather.Value < 0 ? null : columns.Narrow(gather.Value);
        Lists.Make(keys, values, rows, places, starts, total => NewNarrow(gather.Members, total), workers, arrays);
    }

    /// <summary>For each column of values of lists that are met: how many rows a list has on average.</summary>
    readonly Dictionary<int, int> lengths = [];

    void Execute(Lookup lookup)
    {
        var rows = counts[lookup.Rows];
        var left = lookup.Left < 0 ? null : columns.Narrow(lookup.Left);
        int[][] words = [.. lookup.Words.Select(columns.Narrow)];
        var beside = lookup.Beside < 0 ? null : columns.Narrow(lookup.Beside);
        var (index, places, ints) = IndexOf(lookup);
        var groups = KeyIndex.GroupsFor(rows);
        // Lists that are met have an order, which a table has not.
        if (program.KeyTables && lookup.Order is null && words.Length <= 2 && ints > 1 && rows > 0 && rows < 1 << 28 && KeyIndex.NumbersFor(groups, words.Length) <= Array.MaxLength)
        {
            var slots = NewNarrow(lookup.Members, Rows(KeyIndex.NumbersFor(groups, words.Length), 4));
            if (KeyIndex.Table(slots, groups, words, left, rows, lookup.IsAsked == true, beside, workers) is { } table)
            {
                columns.Indexes[lookup.Start] = table;
                NewNarrow(lookup.Start, 1);
                return;
            }

            Release(lookup.Members);
        }

        var starts = NewNarrow(lookup.Start, places + 1);
        var mayFilter = words.Length <= 2 && ints > 1 && lookup.Order is null;
        switch (words)
        {
            case [var word] when ints == 1: Make(new ByNumber(index, left, word, beside)); break;
            case [var first, var second] when ints == 1: Make(new ByNumbers(index, left, first, second, beside)); break;
            case [var word]: Make(new ByWord(index, left, word, beside)); break;
            case [var first, var second]: Make(new ByTwoWords(index, left, first, second, beside)); break;
            default: Make(new ByWords(index, left, words, beside)); break;
        }

        if (mayFilter) columns.Filters[lookup.Start] = new(columns.Narrow(lookup.Members), places, starts[places], words.Length == 2);
        else columns.Filters.Remove(lookup.Start);
        if (lookup.Order is not { } order) return;
        var members = columns.Narrow(lookup.Members);
        var values = NewNarrow(lookup.Values!.Value, starts[places]);
        Arranging.Arrange(starts, places, members, ints, ints == 1 ? 0 : words.Length, columns.Narrow(order), values, workers);
        lengths[lookup.Values!.Value] = starts[places] / Math.Max(places, 1);

        void Make<T>(T listed) where T : struct, IListed => Lists.Make(listed, rows, places, starts, total => NewNarrow(lookup.Members, Rows(mayFilter ? words.Length == 1 ? KeyFiltered<OneWord>.NumbersFor(places) : KeyFiltered<TwoWords>.NumbersFor(places) : (long)total * ints, 4)), workers, arrays);
    }

    void Execute(Compose compose)
    {
        // Every key gets a number: its own place, or that of the first row that has it among all rows of the other side.
        var (fromRows, toRows) = (counts[compose.FromRows], counts[compose.ToRows]);
        var (index, places, ints) = IndexOf(compose.ToWords, toRows, null);
        var (fromKeys, toKeys) = (Narrow(fromRows), Narrow(toRows));
        int[][] fromWords = [.. compose.FromWords.Select(columns.Narrow)], toWords = [.. compose.ToWords.Select(columns.Narrow)];
        var (starts, members) = (Array.Empty<int>(), Array.Empty<int>());
        if (ints > 1)
        {
            starts = Narrow(places + 1);
            var listed = new ByWords(index, null, toWords);
            members = Lists.Make(listed, toRows, places, starts, total => Narrow(Rows((long)total * ints, 4)), workers, arrays);
        }

        Number(fromKeys, fromWords, fromRows);
        Number(toKeys, toWords, toRows);
        if (ints > 1)
        {
            Return(starts);
            Return(members);
        }

        var (from, to) = (columns.Narrow(compose.From), columns.Narrow(compose.To));
        var keys = Math.Max(ints > 1 ? toRows : places, 1);
        var (lastStarts, first, last) = (Narrow(keys + 1), Range(from, fromRows, compose.IsFromSigned), Range(to, toRows, compose.IsToSigned));
        var lists = new List<int[]> { fromKeys, toKeys, lastStarts };
        var isSummed = compose.Writes.Length > 2;

        // With amounts the rows are listed first, and what they say and add is taken in that order.
        var ends = Lists.Make(new ByColumn(toKeys, compose.ToAmount < 0 ? to : null), toRows, keys, lastStarts, Listed, workers, arrays);
        var toAmounts = AmountsOf(compose.ToAmount, ends, lastStarts[keys]);
        if (compose.ToAmount >= 0)
            workers.For(lastStarts[keys], (_, begin, end) =>
            {
                for (var i = begin; i < end; i++) ends[i] = to[ends[i]];
            });
        workers.For(toRows, (_, begin, end) =>
        {
            for (var i = begin; i < Math.Min(end, lastStarts[keys]); i++) ends[i] = (int)((uint)ends[i] - last.Least);
        });

        // The first numbers are places of lists. Where there could be far more of them than rows, each that is there gets the next number in their order.
        const int Spread = 16, Always = 1 << 20;
        var numbers = Narrow(fromRows);
        lists.Add(numbers);
        var fromList = compose.FromAmount < 0 ? null : Listed(fromRows);
        var (meeting, longest) = (new long[workers.PartsOf(fromRows)], new int[workers.PartsOf(fromRows)]);
        workers.For(fromRows, (part, begin, end) =>
        {
            var (sum, most, at) = (0L, 0, begin);
            for (var i = begin; i < end; i++)
            {
                // What meets nothing is out of the way from here on. Where one core has all rows, the others come one after another.
                var count = fromKeys[i] < 0 ? 0 : lastStarts[fromKeys[i] + 1] - lastStarts[fromKeys[i]];
                (sum, most) = (sum + count, Math.Max(most, count));
                if (count == 0 && meeting.Length == 1) continue;
                (fromKeys[at], numbers[at]) = count == 0 ? (-1, -1) : (fromKeys[i], (int)((uint)from[i] - first.Least));
                if (fromList is not null) fromList[at] = i;
                at++;
            }

            if (meeting.Length == 1) fromRows = at;
            (meeting[part], longest[part]) = (sum, most);
        });
        var firsts = first.Count;
        var names = firsts > Math.Max(Always, (long)Spread * fromRows) ? Named(numbers, fromRows, firsts) : null;
        if (names is not null) firsts = names.Length;
        var firstStarts = Narrow((int)firsts + 1);
        lists.Add(firstStarts);
        var middles = Lists.Make(new ByColumn(numbers, fromList is null ? fromKeys : null), fromRows, (int)firsts, firstStarts, Listed, workers, arrays);
        Array? fromAmounts = null;
        if (fromList is not null)
        {
            var found = Listed(firstStarts[(int)firsts]);
            workers.For(firstStarts[(int)firsts], (_, begin, end) =>
            {
                for (var i = begin; i < end; i++) (middles[i], found[i]) = (fromKeys[middles[i]], fromList[middles[i]]);
            });
            fromAmounts = AmountsOf(compose.FromAmount, found, firstStarts[(int)firsts]);
        }

        var all = new Composition(firstStarts, middles, lastStarts, ends, (int)firsts, keys, last.Count, names, meeting.Sum(), longest.Max(), workers)
        {
            Sums = isSummed ? new(fromAmounts, toAmounts, compose.Each, schedule.Columns[compose.Writes[2]] == 'w') : null,
        };
        Collect(all.All(room => new(!isSummed ? "nn" : schedule.Columns[compose.Writes[2]] == 'w' ? "nnw" : "nnn", arrays, room), first.Least, last.Least), compose.Made, compose.Writes);
        foreach (var list in lists) Return(list);

        // What some rows add, in the order of a list of them.
        Array? AmountsOf(int column, int[] list, int count)
        {
            if (column < 0) return null;
            if (schedule.Columns[column] != 'w')
            {
                var (amounts, inOrder) = (columns.Narrow(column), Listed(count));
                workers.For(count, (_, begin, end) =>
                {
                    for (var i = begin; i < end; i++) inOrder[i] = amounts[list[i]];
                });
                return inOrder;
            }

            var (wide, wideInOrder) = (columns.Wide(column), new long[count]);
            workers.For(count, (_, begin, end) =>
            {
                for (var i = begin; i < end; i++) wideInOrder[i] = wide[list[i]];
            });
            return wideInOrder;
        }

        // Puts in place of each number how many smaller ones there are, and gives all that there are in their order.
        int[] Named(int[] numbers, int rows, long range)
        {
            var bits = new ulong[(range + 63) / 64];
            workers.For(rows, (_, begin, end) =>
            {
                for (var i = begin; i < end; i++)
                    if (fromKeys[i] >= 0) Interlocked.Or(ref bits[(uint)numbers[i] >> 6], 1ul << numbers[i]);
            });
            var (before, sum) = (new int[bits.Length], 0);
            for (var w = 0; w < bits.Length; w++)
            {
                before[w] = sum;
                sum += BitOperations.PopCount(bits[w]);
            }

            var names = new int[sum];
            workers.For(bits.Length, (_, begin, end) =>
            {
                for (var w = begin; w < end; w++)
                    for (var (word, at) = (bits[w], before[w]); word != 0; word &= word - 1) names[at++] = (int)(64u * (uint)w + (uint)BitOperations.TrailingZeroCount(word));
            });
            workers.For(rows, (_, begin, end) =>
            {
                for (var i = begin; i < end; i++)
                    if (fromKeys[i] >= 0) numbers[i] = before[(uint)numbers[i] >> 6] + BitOperations.PopCount(bits[(uint)numbers[i] >> 6] & (1ul << numbers[i]) - 1);
            });
            return names;
        }

        int[] Listed(int total)
        {
            var list = Narrow(total);
            lists.Add(list);
            return list;
        }

        // The least number, and how many there could be from there on. Counted from the least, numbers with a sign are in the order of those without one too.
        (uint Least, long Count) Range(int[] numbers, int rows, bool isSigned)
        {
            if (rows == 0) return (0, 1);
            var flip = isSigned ? 1u << 31 : 0;
            var ranges = new (uint Least, uint Most)[workers.PartsOf(rows)];
            workers.For(rows, (part, begin, end) => ranges[part] = Sorting.RangeOf(numbers.AsSpan(begin, end - begin), flip));
            var least = ranges.Min(r => r.Least);
            return (least ^ flip, (long)ranges.Max(r => r.Most) - least + 1);
        }

        void Number(int[] numbers, int[][] words, int rows) => workers.For(rows, (_, begin, end) =>
        {
            Span<int> key = stackalloc int[words.Length];
            for (var i = begin; i < end; i++)
            {
                for (var w = 0; w < words.Length; w++) key[w] = words[w][i];
                var place = key.Length switch { 1 => index.Place(key[0]), 2 => index.Place(key[0], key[1]), _ => index.Place(key) };
                numbers[i] = ints == 1 ? place : -1;
                for (var at = ints == 1 ? 0 : starts[place]; ints > 1 && at < starts[place + 1]; at++)
                {
                    if (!members.AsSpan(at * ints, key.Length).SequenceEqual(key)) continue;
                    numbers[i] = at;
                    break;
                }
            }
        });
    }

    /// <summary>Chooses how rows are found by their keys.</summary>
    /// <returns>How many places there are to look in, even if one is always empty, and how many numbers there are for each row.</returns>
    protected (KeyIndex Index, int Places, int Ints) IndexOf(Lookup lookup)
    {
        var found = IndexOf(lookup.Words, counts[lookup.Rows], lookup.Left < 0 ? null : columns.Narrow(lookup.Left));
        columns.Indexes[lookup.Start] = found.Index;
        return found;
    }

    (KeyIndex Index, int Places, int Ints) IndexOf(int[] keys, int rows, int[]? left)
    {
        const int Apart = 4;
        if (keys.Length > 2) return Hashed();
        var one = RangeOf(columns.Narrow(keys[0]));
        var two = keys.Length > 1 ? RangeOf(columns.Narrow(keys[1])) : (0, 0);
        var numbers = one.Most < one.Least ? 0 : (one.Most - one.Least + 1L) * (two.Most - two.Least + 1L);
        if (numbers > Math.Min((long)Apart * rows, Array.MaxLength - 2)) return Hashed();
        return (new(one.Least, two.Least, two.Most - two.Least + 1, (int)numbers, 1), (int)numbers + 1, 1);

        (KeyIndex, int, int) Hashed()
        {
            var (places, ints) = (Math.Max(rows, 1), KeyIndex.IntsFor(keys.Length));
            return (new(0, 0, 0, places, ints), places, ints);
        }

        (uint Least, uint Most) RangeOf(int[] words)
        {
            var ranges = new (uint Least, uint Most)[workers.PartsOf(rows)];
            workers.For(rows, (part, from, to) =>
            {
                if (left is null)
                {
                    ranges[part] = Sorting.RangeOf(words.AsSpan(from, to - from));
                    return;
                }

                var (low, high) = (uint.MaxValue, 0u);
                for (var i = from; i < to; i++)
                    if (left[i] >= 0) (low, high) = (Math.Min(low, (uint)words[i]), Math.Max(high, (uint)words[i]));
                ranges[part] = (low, high);
            });
            return (ranges.Min(r => r.Least), ranges.Max(r => r.Most));
        }
    }

    void Execute(Keep keep)
    {
        var rows = counts[keep.Rows];
        var flags = columns.Narrow(keep.Flags);

        // Few rows may have room for all of them. Then they need not be counted first.
        var Few = workers.Bounds.ExpandUncountedRows;
        if (rows <= Few && workers.PartsOf(rows) == 1)
        {
            counts[keep.Kept] = Compacting.Keep(flags, 0, rows, NewNarrow(keep.Index, rows), 0, rows);
            return;
        }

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
        workers.For(rows, (part, from, to) => Compacting.Keep(flags, from, to, index, (int)places[part], part + 1 < places.Length ? (int)places[part + 1] : counts[keep.Kept]));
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
        var all = counts[expanded] = Rows(Workers.Accumulate(places), 8);
        var owners = NewNarrow(ownerColumn, all);
        var members = NewNarrow(rowColumn, all);

        // Each core writes as much as every other one, however many rows of another table a row leads to.
        workers.For(all, (_, at, end) =>
        {
            if (at == end) return;
            var part = Array.BinarySearch(places, at);
            if (part < 0) part = ~part - 1;
            while (part + 1 < places.Length && places[part + 1] == at) part++;
            var (row, done) = (Workers.FirstOf(part, places.Length, rows), (int)(at - places[part]));
            while (done >= sizes[row]) done -= sizes[row++];
            for (; at < end; row++, done = 0)
            {
                // Whole vectors, because how many there are cannot be foreseen. What is too much is written over by the next row.
                var (next, first) = (at, starts[row] + done);
                at += Math.Min(sizes[row] - done, end - at);
                if (at > end - Vector<int>.Count)
                {
                    for (var i = next; i < at; i++) (owners[i], members[i]) = (row, first + i - next);
                    continue;
                }

                var (own, member) = (new Vector<int>(row), Vector.CreateSequence(first, 1));
                do
                {
                    own.CopyTo(owners, next);
                    member.CopyTo(members, next);
                    member += new Vector<int>(Vector<int>.Count);
                    next += Vector<int>.Count;
                }
                while (next < at);
            }
        });
    }

    /// <summary>
    /// Sorts by up to 64 bits at a time, from the last to the first. Passes from the lowest bits keep what earlier ones did.
    /// Rows that are in order already stay where they are.
    /// </summary>
    void Execute(Sort sort)
    {
        var rows = counts[sort.Rows];
        var order = NewNarrow(sort.Order, rows);
        Forget();
        if (rows < 2)
        {
            order.AsSpan(0, rows).Clear();
            return;
        }

        // Cores wait for each other several times, so one alone is as fast until there are far more rows than are worth a core elsewhere.
        var workers = this.workers.In(rows / this.workers.Grain >= this.workers.Bounds.SortGrainsForCores);
        Sorting.Word[] words = [.. sort.Words.Select((w, i) => new Sorting.Word(columns[w]!, sort.HalfOfEach[i], (uint)sort.TurnOfEach[i]))];
        var parts = workers.PartsOf(rows);
        var ranges = new (uint Least, uint Most)[parts * words.Length];
        workers.For(rows, (part, from, to) =>
        {
            for (var w = 0; w < words.Length; w++) ranges[part * words.Length + w] = words[w].RangeOf(from, to);
        });
        var (least, bits) = (new uint[words.Length], new int[words.Length]);
        for (var w = 0; w < words.Length; w++)
        {
            (least[w], var most) = ranges[w];
            for (var at = w + words.Length; at < ranges.Length; at += words.Length) (least[w], most) = (Math.Min(least[w], ranges[at].Least), Math.Max(most, ranges[at].Most));
            bits[w] = 32 - BitOperations.LeadingZeroCount(most - least[w]);
        }

        var rowBits = 32 - BitOperations.LeadingZeroCount((uint)(rows - 1));

        // Words that are the same in every row leave the rows as they are.
        if (bits.All(b => b == 0))
        {
            Number();
            sameWords = sort.Order;
            return;
        }

        for (var (end, isFirst) = (words.Length, true); end > 0; isFirst = false)
        {
            var (first, size) = (end, 0);
            while (first > 0 && size + bits[first - 1] <= 64) size += bits[--first];
            var (from, to, isKept) = (first, end, first == 0);
            end = first;
            var keys = Wide(rows);

            // The lowest bits of a key have to wait if its row's place needs their room. As long as the rows of a part are in order their keys stay whole.
            var (cut, whole) = (Math.Max(size + rowBits - 64, 0), new int[parts]);
            workers.For(rows, (part, begin, stop) =>
            {
                const int Some = 1 << 10;
                var all = MemoryMarshal.Cast<long, ulong>(keys.AsSpan());
                whole[part] = stop;
                for (var i = begin; i < stop; i += Some)
                {
                    var next = Math.Min(i + Some, stop);
                    var some = all[i..next];
                    some.Clear();
                    for (var w = from; w < to; w++)
                        if (isFirst) words[w].Append(some, i, least[w], bits[w]);
                        else words[w].Append(some, order.AsSpan(i), least[w], bits[w]);
                    if (whole[part] == stop && !Sorting.IsSorted(all[Math.Max(i - 1, begin)..next])) whole[part] = i;
                    if (whole[part] < stop) Sorting.AppendPlaces(some, i, cut, rowBits);
                }
            });
            var below = 0;
            if (Enumerable.Range(0, parts).All(p => whole[p] == Workers.FirstOf(p + 1, parts, rows) && (p == 0 || (ulong)keys[Workers.FirstOf(p, parts, rows) - 1] <= (ulong)keys[Workers.FirstOf(p, parts, rows)])))
            {
                if (isFirst) Number();
            }
            else
            {
                // Equal keys stay in the order they are in, which their places say even where keys are compared.
                workers.For(rows, (part, begin, _) => Sorting.AppendPlaces(MemoryMarshal.Cast<long, ulong>(keys.AsSpan())[begin..whole[part]], begin, cut, rowBits));
                var before = isFirst ? null : order.AsSpan(0, rows).ToArray();
                if (rows < workers.Bounds.SortFewRows) MemoryMarshal.Cast<long, ulong>(keys.AsSpan(0, rows)).Sort();
                else keys = Pass(keys, rows, rowBits, size - cut, workers);
                workers.For(rows, (_, begin, stop) =>
                {
                    for (var i = begin; i < stop; i++) order[i] = (int)(keys[i] & ((1L << rowBits) - 1)) is var place && before is null ? place : before![place];
                });
                below = cut > 0 ? 64 - size : rowBits;
                if (cut > 0) Settle(keys, order, before, rows, rowBits, cut, Rest, workers);

                // The lowest bits of the keys of some rows, and perhaps more.
                void Rest(Span<ulong> some, ReadOnlySpan<int> of)
                {
                    var (w, has) = (to, 0);
                    while (has < cut) has += bits[--w];
                    some.Clear();
                    for (; w < to; w++) words[w].Append(some, of, least[w], bits[w]);
                }
            }

            if (isKept) sorted = new(sort.Order, sort.Words, keys, [.. Enumerable.Range(from, to - from).Select(w => below + bits.Take(to).Skip(w + 1).Sum())]);
            else Return(keys);
        }

        void Number() => workers.For(rows, (_, begin, stop) =>
        {
            for (var i = begin; i < stop; i++) order[i] = i;
        });
    }

    /// <summary>What is left of the keys of some rows.</summary>
    delegate void RestOf(Span<ulong> some, ReadOnlySpan<int> of);

    /// <summary>
    /// Puts rows in order whose keys are equal in all bits that had room beside their places. Keys that come by chance are hardly ever, so all but nothing is
    /// read again. Afterwards the keys have their lowest bits where the places were, with zeros after them. Those of a row that differs from both of its
    /// neighbors in what is above have no meaning, as nothing that compares it with them asks for it.
    /// </summary>
    /// <param name="before">The order that places are in, or null if they are the rows.</param>
    void Settle(long[] keys, int[] order, int[]? before, int rows, int rowBits, int cut, RestOf rest, Workers workers)
    {
        const int Some = 1 << 10;
        var parts = workers.PartsOf(rows);
        var (places, lowest, longest, apart) = ((1L << rowBits) - 1, (1ul << cut) - 1, parts == 1 ? rows : rows / (4 * parts), new System.Collections.Concurrent.ConcurrentBag<(int First, int End)>());
        workers.For(rows, (_, begin, stop) =>
        {
            var (at, own, of, left, ends) = (begin, new int[2 * Some], new int[2 * Some], new ulong[2 * Some], new List<int>());

            // Rows that are equal belong to the core that has the first of them.
            while (at > 0 && at < stop && IsSame(at)) at++;
            while (at < stop)
            {
                var count = 0;
                ends.Clear();
                while (at < stop && count < Some)
                {
                    var second = Sorting.NextEqual(MemoryMarshal.Cast<long, ulong>(keys.AsSpan()), at + 1, Math.Min(stop + 1, rows), rowBits);
                    if (second < 0)
                    {
                        at = stop;
                        break;
                    }

                    var first = second - 1;
                    for (at = second + 1; at < rows && IsSame(at);) at++;
                    if (at - first > longest)
                    {
                        apart.Add((first, at));
                        continue;
                    }

                    if (count + at - first > own.Length)
                    {
                        Array.Resize(ref own, 2 * (count + at - first));
                        Array.Resize(ref of, own.Length);
                        Array.Resize(ref left, own.Length);
                    }

                    for (var i = first; i < at; i++) (own[count], of[count++]) = (i, order[i]);
                    ends.Add(count);
                }

                rest(left.AsSpan(0, count), of.AsSpan(0, count));
                for (var i = 0; i < count; i++) left[i] = (left[i] & lowest) << rowBits | (ulong)(keys[own[i]] & places);
                var from = 0;
                foreach (var end in ends)
                {
                    var some = left.AsSpan(from, end - from);
                    if (!Sorting.IsSorted(some)) Sort(MemoryMarshal.Cast<ulong, long>(some));
                    for (var i = from; i < end; i++) Put(own[i], (long)left[i]);
                    from = end;
                }
            }
        });

        // What is too much for one core.
        foreach (var (first, end) in apart)
        {
            var (count, left) = (end - first, Wide(end - first));
            workers.For(count, (_, begin, stop) =>
            {
                var some = MemoryMarshal.Cast<long, ulong>(left.AsSpan(begin, stop - begin));
                rest(some, order.AsSpan(first + begin, stop - begin));
                for (var i = 0; i < some.Length; i++) some[i] = (some[i] & lowest) << rowBits | (ulong)(keys[first + begin + i] & places);
            });
            left = Pass(left, count, rowBits, cut, workers);
            workers.For(count, (_, begin, stop) =>
            {
                for (var i = begin; i < stop; i++) Put(first + i, left[i]);
            });
            Return(left);
        }

        bool IsSame(int row) => (ulong)(keys[row - 1] ^ keys[row]) >> rowBits == 0;

        void Sort(Span<long> some)
        {
            // Fewer are compared.
            if (some.Length < Some)
            {
                MemoryMarshal.Cast<long, ulong>(some).Sort();
                return;
            }

            var most = Math.Clamp(BitOperations.Log2((uint)some.Length) - 1, 8, Sorting.MostBits);
            var (other, shifts) = (new long[some.Length], Sorting.Shifts(rowBits, cut, most));
            Sorting.SortNear(some, other, shifts, new int[(shifts.Length - 1) << most], workers.Bounds.SortFewRows);
            if (shifts.Length % 2 == 0) other.CopyTo(some);
        }

        void Put(int at, long left)
        {
            var place = (int)(left & places);
            order[at] = before is null ? place : before[place];
            keys[at] = keys[at] & ~places | (long)((ulong)left >> rowBits << (rowBits - cut));
        }
    }

    /// <summary>Sorts keys by some of their bits. Whatever is below these must be in order already.</summary>
    /// <returns>The sorted keys. The array that was given may be gone.</returns>
    long[] Pass(long[] keys, int rows, int from, int size, Workers all)
    {
        // Every part counts for itself, so there are no more than there are cores, and few places where parts are small.
        var workers = all with { Grain = Math.Max(all.Grain, rows / all.Count + 1) };
        var (parts, isFar) = (workers.PartsOf(rows), Sorting.IsFar(rows));
        var target = Wide(rows);
        if (parts > 1 && isFar && size > Sorting.MostBits && PassFromTop(keys, target, rows, from, size, workers))
            return Kept(isTarget: Sorting.Shifts(from, size - Sorting.MostBits, Sorting.MostBits).Length % 2 != 0);

        var most = Math.Clamp(BitOperations.Log2((uint)(rows / parts)) - (parts == 1 ? 1 : 4), 8, parts == 1 && isFar ? Sorting.MostBitsFar : Sorting.MostBits);
        var shifts = Sorting.Shifts(from, size, most);
        if (parts == 1)
        {
            Sorting.SortNear(keys.AsSpan(0, rows), target.AsSpan(0, rows), shifts, new int[(shifts.Length - 1) << most], workers.Bounds.SortFewRows);
            return Kept(isTarget: shifts.Length % 2 == 0);
        }

        for (var pass = 0; pass + 1 < shifts.Length; pass++)
        {
            var (shift, digits) = (shifts[pass], 1 << (shifts[pass + 1] - shifts[pass]));
            var places = new int[parts * digits];
            var (keys1, keys2) = (keys, target);
            workers.For(rows, (part, begin, stop) => Sorting.Count(keys1, begin, stop, shift, places.AsSpan(part * digits, digits)));
            Accumulate(places, digits);
            workers.For(rows, (part, begin, stop) =>
            {
                var own = places.AsSpan(part * digits, digits);
                if (isFar) Sorting.MoveFar(keys1, begin, stop, shift, own, keys2);
                else Sorting.Move(keys1, begin, stop, shift, own, keys2);
            });
            (keys, target) = (target, keys);
        }

        return Kept(isTarget: false);

        long[] Kept(bool isTarget)
        {
            Return(isTarget ? keys : target);
            return isTarget ? target : keys;
        }
    }

    /// <summary>Turns how many keys of each part have a digit into where the first of them goes.</summary>
    static void Accumulate(Span<int> places, int digits)
    {
        var place = 0;
        for (var digit = 0; digit < digits; digit++)
            for (var at = digit; at < places.Length; at += digits)
                (places[at], place) = (place, place + places[at]);
    }

    /// <summary>
    /// Sorts keys that are more than the last cache holds on several cores. The highest digit goes first, and after that each core sorts
    /// what fits in its own cache. So all keys go to memory and back only twice.
    /// </summary>
    /// <returns>False if nothing was done, because too many keys have the same digit for one core.</returns>
    bool PassFromTop(long[] keys, long[] target, int rows, int from, int size, Workers workers)
    {
        const int Digits = 1 << Sorting.MostBits;
        var (parts, shift) = (workers.PartsOf(rows), from + size - Sorting.MostBits);
        var (places, starts, longest) = CountTop(keys, rows, shift, Digits, workers);
        if (longest > rows / (4 * parts)) return false;
        workers.For(rows, (part, begin, stop) => Sorting.MoveFar(keys, begin, stop, shift, places.AsSpan(part * Digits, Digits), target));
        var shifts = Sorting.Shifts(from, size - Sorting.MostBits, Sorting.MostBits);
        var groups = 16 * parts;
        workers.Each(groups, group =>
        {
            var own = new int[(shifts.Length - 1) * Digits];
            for (var digit = Digits * group / groups; digit < Digits * (group + 1) / groups; digit++)
            {
                var (first, count) = (starts[digit], starts[digit + 1] - starts[digit]);
                Sorting.SortNear(target.AsSpan(first, count), keys.AsSpan(first, count), shifts, own, workers.Bounds.SortFewRows);
            }
        });
        return true;
    }

    /// <summary>Counts the highest digit of keys.</summary>
    /// <returns>Where the keys of each part with each digit go, where those of each digit begin, and how many the longest one has.</returns>
    static (int[] Places, int[] Starts, int Longest) CountTop(long[] keys, int rows, int shift, int digits, Workers workers)
    {
        var places = new int[workers.PartsOf(rows) * digits];
        workers.For(rows, (part, begin, stop) => Sorting.Count(keys, begin, stop, shift, places.AsSpan(part * digits, digits)));
        Accumulate(places, digits);
        var (starts, longest) = (new int[digits + 1], 0);
        places.AsSpan(0, digits).CopyTo(starts);
        starts[digits] = rows;
        for (var digit = 0; digit < digits; digit++) longest = Math.Max(longest, starts[digit + 1] - starts[digit]);
        return (places, starts, longest);
    }

    /// <summary>What the last sort left, for as long as its order is needed.</summary>
    SortedKeys? sorted;

    /// <summary>The order of the last sort whose words were the same in every row, so that all its rows are one group.</summary>
    int sameWords = -1;

    void Forget()
    {
        sameWords = -1;
        if (sorted is null) return;
        Return(sorted.Keys);
        sorted = null;
    }

    /// <summary>
    /// Finds the groups that a sort would be divided into without sorting the rows, where only what each group has is wanted and there
    /// are far fewer of them than rows. The answer is false if it has to be sorted.
    /// </summary>
    bool ByTable(Sort sort)
    {
        Forget();
        if (grouped.Remove(sort.Order, out var left)) Return(left.Ids);
        if (!groupable.TryGetValue(sort, out var found)) groupable[sort] = found = Grouping.PartsOf(list, sort, lasts: true);
        var rows = counts[sort.Rows];
        if (sort.Halves is not null || found is not var (_, parts) || rows < this.workers.Bounds.GroupByTableRows) return false;
        var workers = this.workers.In(rows / this.workers.Grain >= this.workers.Bounds.SortGrainsForCores);
        var ids = Narrow(rows);
        if (Hashing.Group([.. sort.Words.Select(columns.Narrow)], sort.TurnOfEach, rows, ids, workers) is not { } firsts)
        {
            Return(ids);
            return false;
        }

        grouped[sort.Order] = new(sort.Order, sort.Rows, ids, firsts) { Left = parts.Count };
        return true;
    }

    void Used(Grouped found)
    {
        if (--found.Left > 0) return;
        Return(found.Ids);
        grouped.Remove(found.Order);
    }

    /// <summary>Each core has totals of its own where there are few groups, and otherwise all add to the same ones.</summary>
    void Total(GroupTotal total, Grouped found)
    {
        var (rows, groups) = (counts[total.Rows], found.Firsts.Length);
        var (values, ids) = (columns.Wide(total.Value), found.Ids);
        var totals = NewWide(total.Total, groups);
        Array.Clear(totals, 0, groups);
        var parts = workers.Count == 1 || rows < LeastShared ? 1 : workers.Count;
        if (parts == 1)
        {
            for (var i = 0; i < rows; i++) totals[ids[i]] = unchecked(totals[ids[i]] + values[i]);
        }
        else if ((long)groups * parts <= rows / 4)
        {
            var own = new long[parts][];
            workers.Each(parts, p =>
            {
                var sums = own[p] = new long[groups];
                var to = Workers.FirstOf(p + 1, parts, rows);
                for (var i = Workers.FirstOf(p, parts, rows); i < to; i++) sums[ids[i]] = unchecked(sums[ids[i]] + values[i]);
            });
            foreach (var sums in own)
                for (var g = 0; g < groups; g++)
                    totals[g] = unchecked(totals[g] + sums[g]);
        }
        else
        {
            workers.For(rows, (_, from, to) =>
            {
                for (var i = from; i < to; i++) Interlocked.Add(ref totals[ids[i]], values[i]);
            });
        }
    }

    /// <summary>The fewest rows for which what each group has is found by several cores.</summary>
    int LeastShared => workers.Bounds.SharedRows;

    /// <summary>The best row of each group that a table found, by some words: with none of them, the first or the last row.</summary>
    void Best(int row, int[][] words, bool last, Grouped found)
    {
        var (rows, groups) = (counts[found.Rows], found.Firsts.Length);
        var ids = found.Ids;
        var parts = workers.Count == 1 || rows < LeastShared || (long)groups * workers.Count > rows / 4 ? 1 : workers.Count;
        var own = new int[parts][];
        workers.Each(parts, p =>
        {
            var chosen = own[p] = new int[groups];
            Array.Fill(chosen, -1);
            var to = Workers.FirstOf(p + 1, parts, rows);
            for (var row = Workers.FirstOf(p, parts, rows); row < to; row++)
                if (chosen[ids[row]] is var before && (before < 0 || IsBetter(row, before)))
                    chosen[ids[row]] = row;
        });
        var result = NewNarrow(row, groups);
        own[0].CopyTo(result, 0);
        for (var p = 1; p < parts; p++)
            for (var g = 0; g < groups; g++)
                if (own[p][g] >= 0 && (result[g] < 0 || IsBetter(own[p][g], result[g])))
                    result[g] = own[p][g];

        bool IsBetter(int row, int than)
        {
            foreach (var word in words)
                if (word[row] != word[than])
                    return last ? (uint)word[row] > (uint)word[than] : (uint)word[row] < (uint)word[than];
            return last ? row > than : row < than;
        }
    }

    /// <summary>A closure as rows of bits, if the numbers of rows call for that. Then what was found before counts as nothing.</summary>
    void Execute(Close close)
    {
        var of = close.Closure;
        var (before, links) = (counts[close.BeforeRows], counts[of[4]]);
        var found = Closing.Find(
            of[0] == 0, columns.Narrow(of[2]), columns.Narrow(of[3]), before, columns.Narrow(of[5]), columns.Narrow(of[6]), links, of[7], of[8],
            (options.Memory ?? long.MaxValue) - used, workers, arrays);
        var rows = counts[of[9]] = found?.First.Length ?? 0;
        var (first, second) = (NewNarrow(of[10], rows), NewNarrow(of[11], rows));
        if (found is not var (ones, others)) return;
        ones.CopyTo(first, 0);
        others.CopyTo(second, 0);
        counts[close.BeforeRows] = 0;
    }

    void Execute(Divide divide)
    {
        var rows = counts[divide.Rows];
        var order = divide.Order < 0 ? null : columns.Narrow(divide.Order);
        if (divide.Order >= 0 && divide.Order == sameWords && rows > 0)
        {
            counts[divide.Groups] = 1;
            var one = NewNarrow(divide.Start, 2);
            (one[0], one[1]) = (0, rows);
            return;
        }

        int[][] words = [.. divide.Words.Select(columns.Narrow)];
        var places = new long[workers.PartsOf(rows)];
        if (sorted is { } known && known.Order == divide.Order && known.ShiftFor(divide.Words) is var shift and >= 0)
        {
            workers.For(rows, (part, from, to) => places[part] = Sorting.CountGroups(MemoryMarshal.Cast<long, ulong>(known.Keys), from, to, shift));
            var all = counts[divide.Groups] = (int)Workers.Accumulate(places);
            var found = NewNarrow(divide.Start, all + 1);
            workers.For(rows, (part, from, _) =>
                Sorting.FindGroups(MemoryMarshal.Cast<long, ulong>(known.Keys), from, shift, found, (int)places[part], part + 1 < places.Length ? (int)places[part + 1] : all));
            found[all] = rows;
            return;
        }

        workers.For(rows, (part, from, to) => places[part] = order is null ? Sorting.CountGroups(words, from, to) : CountBegins(from, to));
        var groups = counts[divide.Groups] = (int)Workers.Accumulate(places);
        var starts = NewNarrow(divide.Start, groups + 1);
        workers.For(rows, (part, from, to) =>
        {
            var at = (int)places[part];
            if (order is null)
            {
                Sorting.FindGroups(words, from, starts, at, part + 1 < places.Length ? (int)places[part + 1] : groups);
                return;
            }

            for (var i = from; i < to; i++)
                if (Begins(i))
                    starts[at++] = i;
        });
        starts[groups] = rows;

        long CountBegins(int from, int to)
        {
            var begins = 0L;
            for (var i = from; i < to; i++) begins += Begins(i) ? 1 : 0;
            return begins;
        }

        bool Begins(int i)
        {
            if (i == 0) return true;
            var (row, before) = (order![i], order[i - 1]);
            foreach (var word in words)
                if (word[row] != word[before])
                    return true;
            return false;
        }
    }

    /// <summary>
    /// One pass over the groups that were found already. Only a group that goes on from one part to the next has a best row in each,
    /// and those are compared in the end.
    /// </summary>
    void Execute(PickBest best)
    {
        var (rows, groups) = (counts[best.Rows], counts[best.Groups]);
        var order = best.Order < 0 ? null : columns.Narrow(best.Order);
        var starts = columns.Narrow(best.Start);
        int[][] words = [.. best.Words.Select(columns.Narrow)];
        var result = NewNarrow(best.Row, groups);

        // The largest word is the smallest once its bits are turned around.
        var (turn, turnRow) = best.Last ? (uint.MaxValue, int.MaxValue) : (0u, 0);
        var ends = new (int Group, int Row)[2 * workers.PartsOf(rows)];
        Array.Fill(ends, (-1, -1));
        workers.For(rows, (part, from, to) =>
        {
            if (from == to) return;
            var group = Array.BinarySearch(starts, 0, groups + 1, from);
            if (group < 0) group = ~group - 1;
            while (from < to)
            {
                var (begin, end) = (from, Math.Min(to, starts[group + 1]));
                var chosen = words is [var only] ? BestOfOne(only, from, end) : BestOf(from, end);
                if (begin == starts[group] && end == starts[group + 1]) result[group] = chosen;
                else ends[2 * part + (ends[2 * part].Group < 0 ? 0 : 1)] = (group, chosen);
                (from, group) = (end, group + 1);
            }
        });
        var before = -1;
        foreach (var (group, row) in ends)
        {
            if (group < 0) continue;
            if (group != before || IsBetter(row, result[group])) result[group] = row;
            before = group;
        }

        int BestOfOne(int[] only, int from, int end)
        {
            var (least, chosen) = (ulong.MaxValue, 0);
            for (; from < end; from++)
            {
                var row = order is null ? from : order[from];
                var key = (ulong)((uint)only[row] ^ turn) << 32 | (uint)(row ^ turnRow);
                if (key < least) (least, chosen) = (key, row);
            }

            return chosen;
        }

        int BestOf(int from, int end)
        {
            var chosen = order is null ? from : order[from];
            for (from++; from < end; from++)
                if ((order is null ? from : order[from]) is var row && IsBetter(row, chosen))
                    chosen = row;
            return chosen;
        }

        bool IsBetter(int row, int than)
        {
            foreach (var word in words)
                if (word[row] != word[than])
                    return ((uint)word[row] ^ turn) < ((uint)word[than] ^ turn);
            return (row ^ turnRow) < (than ^ turnRow);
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
        var isFar = 2L * sizeof(long) * rows > Sorting.LastCache;

        // One core need not add them up first.
        var places = new long[workers.PartsOf(rows)];
        if (places.Length > 1) workers.For(rows, (part, from, to) => places[part] = Moving.Total(amounts.AsSpan(from, to - from)));
        Workers.Accumulate(places);
        workers.For(rows, (part, from, to) => Moving.RunningTotal(amounts.AsSpan(from, to - from), before.AsSpan(from), places[part], isFar));
    }

    void Execute(Take take)
    {
        for (var c = 0; c < take.From.Length; c++) CopyRows(take.From[c], take.To[c], columns.Narrow(take.Index), counts[take.Rows]);
    }

    /// <summary>Makes a column of some rows of another.</summary>
    void CopyRows(int source, int target, int[] index, int rows)
    {
        New(target, rows);
        workers.For(rows, schedule.Columns[source] == 'w' ? Copy(columns.Wide(source), columns.Wide(target)) : Copy(columns.Narrow(source), columns.Narrow(target)));

        Action<int, int, int> Copy<T>(T[] from, T[] to) => (_, begin, end) =>
        {
            for (var i = begin; i < end; i++) to[i] = from[index[i]];
        };
    }

    void Execute(Concat concat)
    {
        var all = 0L;
        foreach (var part in concat.Rows) all += counts[part];
        var total = Rows(all, 4);
        counts[concat.Total] = total;
        for (var c = 0; c < concat.To.Length; c++)
        {
            New(concat.To[c], total);
            var at = 0;
            for (var part = 0; part < concat.Rows.Length; part++)
            {
                var rows = counts[concat.Rows[part]];
                if (rows == 0) continue;
                Moving.Copy(columns[concat.From[part][c]]!, columns[concat.To[c]]!, at, rows, workers);
                at += rows;
            }
        }
    }

    void Execute(Scatter scatter)
    {
        var places = counts[scatter.Places];
        if (schedule.Columns[scatter.Result] == 'w')
        {
            if (scatter.Rest is { } wideRest) Moving.Fill(NewWide(scatter.Result, places), wideRest, workers);
            else if (scatter.IsWhole == true) NewWide(scatter.Result, places);
            var (wide, where, from64) = (columns.Wide(scatter.Result), scatter.At < 0 ? [] : columns.Narrow(scatter.At), scatter.Value < 0 ? [] : columns.Wide(scatter.Value));
            workers.For(counts[scatter.Rows], (_, from, to) =>
            {
                for (var i = from; i < to; i++) wide[where[i]] = from64[i];
            });
            return;
        }

        if (scatter.Rest is { } rest) Moving.Fill(NewNarrow(scatter.Result, places), rest, workers);
        else if (scatter.IsWhole == true) NewNarrow(scatter.Result, places);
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
