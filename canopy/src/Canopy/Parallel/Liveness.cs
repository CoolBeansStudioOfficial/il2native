namespace Canopy.Parallel;

/// <summary>Where each column is used last, which the schedule already says. Its room is free after that.</summary>
sealed class Liveness
{
    readonly List<int>[] ends;

    /// <param name="keepsFacts">Whether every fact is wanted at the end, and not only the outputs.</param>
    /// <param name="commands">The schedule's commands in the order in which they are run.</param>
    public Liveness(Schedule schedule, bool keepsFacts, IReadOnlyList<Command> commands)
        : this(commands, KeptBy(schedule, keepsFacts))
    {
    }

    /// <summary>One round of a loop, which ends nothing but what it began.</summary>
    /// <param name="commands">Its commands in the order in which they are run.</param>
    public Liveness(Loop loop, IReadOnlyList<Command> commands)
        : this(commands, column => !loop.Own.Contains(column))
    {
    }

    /// <summary>Commands that end only some columns, which nobody else knows.</summary>
    public Liveness(IReadOnlySet<int> own, IReadOnlyList<Command> commands)
        : this(commands, column => !own.Contains(column))
    {
    }

    Liveness(IReadOnlyList<Command> commands, Func<int, bool> isKept)
    {
        ends = new List<int>[commands.Count];
        for (var i = 0; i < ends.Length; i++) ends[i] = [];
        var seen = new HashSet<int>();
        for (var i = ends.Length - 1; i >= 0; i--)
            foreach (var column in ColumnsOf(commands[i]))
                if (column >= 0 && !isKept(column) && seen.Add(column))
                    ends[i].Add(column);
    }

    static Func<int, bool> KeptBy(Schedule schedule, bool keepsFacts) =>
        schedule.Facts.Where(f => f.IsOutput || keepsFacts).SelectMany(f => f.Columns.Concat(f.Unknown))
            .Concat(schedule.Rules.Select(r => r.Bytes)).ToHashSet().Contains;

    /// <summary>The columns no later command needs.</summary>
    public IReadOnlyList<int> LastUsedBy(int command) => ends[command];

    /// <summary>What a push that searches from many starts writes.</summary>
    static IEnumerable<int> Searched(Push push) => push.Searches < 0 ? [] : new[] { push.Parameters, push.Rows, push.Values }.Where(c => c >= 0);

    /// <summary>The columns a command writes.</summary>
    public static IEnumerable<int> WrittenBy(Command command) => command switch
    {
        Apply c => c.Writes,
        Keep c => [c.Index],
        Expand c => c.Places is { } places ? [places] : [c.Owner, c.Row],
        Sort c => [c.Order],
        Divide c => [c.Start],
        Pick c => [c.Row],
        Grouping c => c.Body.SelectMany(WrittenBy),
        PickBest c => [c.Row],
        GroupTotal c => [c.Total],
        RunningTotal c => [c.Before],
        Take c => c.To,
        Concat c => c.To,
        Settle c => [.. c.To, c.Index],
        Scatter c => [c.Result],
        Mark c => [.. c.Marks, c.Changed],
        Update c => c.Changes,
        Either => [],
        Push c => [.. c.Marks, c.Changed, .. Searched(c)],
        Collapse c => [c.Group],
        Merge c => [.. c.Known, c.Index, c.First, c.Count, c.Next, c.New, c.Changed, .. c.Own],
        Prefer c => c.Lists,
        Cover c => c.Columns,
        Produce c => [.. c.Writes, .. c.Changes],
        Emplace c => c.FindsSizes ? [.. c.Writes, c.Sizes] : c.Writes,
        Compact c => c.Writes,
        Climb c => [.. c.Writes, c.Done],
        Ascend c => [.. c.Writes, c.Waits],
        Rise c => [.. c.Writes, c.Words],
        Walk c => [c.Marks],
        Fold c => c.Results.SelectMany(r => r.Columns.Append(r.Flags)),
        Along c => [.. c.Results.SelectMany(r => r.Columns.Append(r.Bytes)), .. c.Changes, .. c.Class < 0 ? [] : new[] { c.Before }, .. c.Classify < 0 ? [] : new[] { c.Class }, .. c.After < 0 ? [] : new[] { c.After }],
        Chain c => [.. c.Words, c.Heads, c.Next],
        Quotient => [],
        Gather c => [c.Start, c.Members],
        Lookup c => c.Values is { } values ? [c.Start, c.Members, values] : [c.Start, c.Members],
        Close c => c.Closure[10..],
        Compose c => c.Writes,
        Unpack c => [c.Index],
        Count c => [c.Numbers],
        Loop c => c.Body.SelectMany(WrittenBy),
        Skip c => c.Body.SelectMany(WrittenBy),
        Flow c => [c.Control, .. c.Facts.SelectMany(f => f.All), .. c.Closure.Length > 0 ? c.Closure[10..] : []],
        Advance c => [.. c.Facts.SelectMany(f => f.All), .. c.Closure.Length > 0 ? c.Closure[10..] : []],
        WriteBytes c => [c.Output],
        Carry c => c.To,
        Break or Tally or MustEqual or Unsupported => [],
        _ => throw new NotSupportedException(command.GetType().Name),
    };

    /// <summary>Every column a command reads or writes.</summary>
    public static IEnumerable<int> ColumnsOf(Command command) => command switch
    {
        Apply c => [.. c.Reads, .. c.Writes],
        Keep c => [c.Flags, c.Index],
        Expand c => [c.Start, c.Count, .. WrittenBy(c)],
        Sort c => [.. c.Words, c.Order],
        Divide c => [.. c.Words, c.Order, c.Start],
        Pick c => [c.Order, c.Start, c.Row],
        Grouping c => c.Body.SelectMany(ColumnsOf),
        PickBest c => [.. c.Words, c.Order, c.Start, c.Row],
        GroupTotal c => [c.Value, c.Order, c.Start, c.Total],
        RunningTotal c => [c.Amount, c.Before],
        Take c => [c.Index, .. c.From, .. c.To],
        Concat c => [.. c.From.SelectMany(f => f), .. c.To],
        Settle c => [.. c.From, .. c.Words, .. c.To, c.Index],
        Scatter c => [c.At, c.Value, c.Result],
        Mark c => [.. c.Reads, .. c.Marks, c.Changed],
        Update c => [.. c.Reads, .. c.Changes],
        Either => [],
        Push c => [.. c.Reads, .. c.Marks, c.Changed, .. Searched(c)],
        Collapse c => [c.From, c.To, c.Group],
        Merge c => [.. c.Words, .. c.From, .. WrittenBy(c)],
        Prefer c => c.Lists,
        Cover c => c.Columns,
        Produce c => [.. c.Reads, .. c.Writes, .. c.Changes],
        Emplace c => [.. c.Reads, c.Sizes, .. c.Writes],
        Compact c => [.. c.Reads, .. c.Writes],
        Climb c => [.. c.Reads, c.Link, .. WrittenBy(c)],
        Rise c => [.. c.Reads, c.Link, .. WrittenBy(c)],
        Ascend c => [.. c.Reads, c.Link, c.Start, c.Members, .. WrittenBy(c)],
        Walk c => [c.From, c.Link, c.Marks],
        Fold c => [.. c.Reads, .. WrittenBy(c)],
        Along c => [.. c.Reads, .. c.Class < 0 ? [] : new[] { c.Class }, .. WrittenBy(c)],
        Chain c => [.. c.Reads, .. WrittenBy(c)],
        Quotient => [],
        Gather c => [c.Key, c.Value, c.Start, c.Members],
        Lookup c => [c.Left, .. c.Words, c.Start, c.Members, c.Order ?? -1, c.Values ?? -1, c.Beside],
        Compose c => [.. c.FromWords, c.From, .. c.ToWords, c.To, .. new[] { c.FromAmount, c.ToAmount }.Where(a => a >= 0), .. c.Writes],
        Close c => [c.Closure[2], c.Closure[3], c.Closure[5], c.Closure[6], .. c.Closure[10..]],
        Unpack c => [c.Bits, c.Index],
        Count c => [.. c.Reads, c.Numbers],
        Loop c => c.Body.SelectMany(ColumnsOf),
        Skip c => c.Body.SelectMany(ColumnsOf),
        Flow c => [.. c.Reads, .. WrittenBy(c), .. c.Closure.Length > 0 ? new[] { c.Closure[2], c.Closure[3], c.Closure[5], c.Closure[6] } : []],
        Advance c => [.. c.Reads, .. WrittenBy(c), .. c.Closure.Length > 0 ? new[] { c.Closure[2], c.Closure[3], c.Closure[5], c.Closure[6] } : []],
        Carry c => [.. c.From, .. c.To],
        Break or Tally or MustEqual or Unsupported => [],
        WriteBytes c => [c.Length, c.First, c.Second, c.Third, c.Input, c.Output],
        _ => throw new NotSupportedException(command.GetType().Name),
    };
}
