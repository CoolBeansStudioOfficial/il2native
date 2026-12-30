namespace Canopy.Parallel;

/// <summary>Sorts commands into levels. Those of one level need nothing from each other.</summary>
static class Levels
{
    /// <summary>The most commands of a level. All of them hold their memory at the same time.</summary>
    const int Most = 8;

    public static IReadOnlyList<IReadOnlyList<Command>> Of(IReadOnlyList<Command> commands)
    {
        var levels = new List<List<Command>>();

        // For each column (even) and row count (odd) the first level that may read it, and the first that may write it.
        var (readable, writable) = (new Dictionary<int, int>(), new Dictionary<int, int>());
        var first = 0;
        foreach (var command in commands)
        {
            // Nothing moves across the end of a round, or across what is handed to the next.
            var isBoundary = IsBoundary(command);
            var (reads, writes) = Needs(command);
            var level = isBoundary ? levels.Count : first;
            foreach (var read in reads) level = Math.Max(level, readable.GetValueOrDefault(read));
            foreach (var write in writes) level = Math.Max(level, Math.Max(readable.GetValueOrDefault(write), writable.GetValueOrDefault(write)));
            foreach (var read in reads) writable[read] = Math.Max(writable.GetValueOrDefault(read), level + 1);
            foreach (var write in writes) readable[write] = writable[write] = level + 1;
            if (isBoundary) first = level + 1;
            while (levels.Count <= level) levels.Add([]);
            levels[level].Add(command);
        }

        return [.. levels.SelectMany(l => l.Chunk(Most))];
    }

    /// <summary>Whether nothing may move across a command.</summary>
    public static bool IsBoundary(Command command) => command is Break or Carry or Loop or Skip or Collapse or Flow or Advance;

    /// <summary>What a command reads and writes: each column as an even number, and each row count as an odd one.</summary>
    public static (HashSet<int> Reads, HashSet<int> Writes) Needs(Command command)
    {
        var written = Liveness.WrittenBy(command).ToHashSet();

        // What is changed in place is read too, and so must come after whoever wrote it.
        var reads = Liveness.ColumnsOf(command).Where(c => c >= 0 && !written.Contains(c)).Select(c => 2 * c).ToHashSet();
        var writes = written.Select(c => 2 * c).ToHashSet();
        var (countsRead, countsWritten) = Counts(command);
        reads.UnionWith(countsRead.Select(c => 2 * c + 1));
        writes.UnionWith(countsWritten.Select(c => 2 * c + 1));
        return (reads, writes);
    }

    /// <summary>The row counts a command reads, and those it writes.</summary>
    static (int[] Reads, int[] Writes) Counts(Command command) => command switch
    {
        Apply c => ([c.Rows, .. c.Counts], []),
        Keep c => ([c.Rows], [c.Kept]),
        Expand c => ([c.Rows], [c.Expanded]),
        Sort c => ([c.Rows], []),
        Divide c => ([c.Rows], [c.Groups]),
        Pick c => ([c.Groups], []),
        Grouping c => ([c.Sort.Rows], [c.Divide.Groups]),
        PickBest c => ([c.Rows, c.Groups], []),
        GroupTotal c => ([c.Rows, c.Groups], []),
        RunningTotal c => ([c.Rows], []),
        Take c => ([c.Rows], []),
        Concat c => (c.Rows, [c.Total]),
        Scatter c => ([c.Rows, c.Places], []),
        Update c => ([c.Rows, .. c.Counts], []),
        Either c => ([c.Rows, c.Condition], [c.Result]),
        Mark c => ([c.Rows, .. c.Counts, .. c.Swept >= 0 ? new[] { c.SweptRows } : [], .. c.Waiting >= 0 ? new[] { c.Waiting } : []], c.Left >= 0 ? [c.Left] : []),
        Break c => (c.Counts, []),
        Carry c => (c.CountsFrom, c.CountsTo),
        Tally c => ([c.Rows], [c.Total]),
        Count c => ([c.Rows, .. c.Counts], c.Results),
        Push c => ([.. c.Facts, .. c.Counts], c.Searches < 0 ? [c.News, c.Rounds] : [c.News, c.Rounds, c.Found]),
        Collapse c => ([c.Links, c.Rows], []),
        Settle c => ([c.Rows, c.KeyRows], [c.Made]),
        Merge c => ([c.Rows, c.KeyRows], [c.KnownRows, c.NewRows, c.ChangedRows]),
        Cover c => ([c.KeyRows], []),
        Prefer c => ([c.Improving], []),
        Fold c => ([c.Rows, .. c.Counts, .. c.Results.Where(r => r.Counted < 0).Select(r => r.Rows)], [.. c.Results.Where(r => r.Counted >= 0).Select(r => r.Rows)]),
        Along c => ([c.Rows, .. c.Counts], [.. c.Results.Select(r => r.Rows)]),
        Climb c => ([c.Rows, .. c.Counts], [c.Loops]),
        Rise c => ([c.Rows, .. c.Counts], [c.Loops]),
        Ascend c => ([c.Rows, .. c.Counts], [c.Loops]),
        Walk c => ([c.Rows], [c.Loops]),
        Emplace c => ([c.Rows, .. c.Counts], [c.Made]),
        Produce c => ([c.Rows, .. c.Counts], [c.Made]),
        Compact c => ([c.Rows, .. c.Counts], [c.Made]),
        Chain c => ([c.Rows, .. c.Counts], []),
        Quotient c => ([c.Rows], [c.Result]),
        Gather c => ([c.Rows, c.Places], []),
        Lookup c => ([c.Rows], []),
        Close c => ([c.BeforeRows, c.Closure[4]], [c.BeforeRows, c.Closure[9]]),
        Compose c => ([c.FromRows, c.ToRows], [c.Made]),
        Unpack c => ([c.Words], [c.Kept]),
        Flow c => (
            [.. c.Given, .. c.Counts, .. c.Closure.Length > 0 ? new[] { c.Closure[4] } : [], .. c.Facts.Select(f => f.Candidates), .. c.Facts.Select(f => f.Places).Where(p => p >= 0)],
            [.. c.Facts.Select(f => f.Rows), .. c.Made, .. c.Closure.Length > 0 ? new[] { c.Closure[9] } : []]),
        Advance c => (
            [.. c.Given, .. c.Counts, .. c.Closure.Length > 0 ? new[] { c.Closure[4] } : [], .. c.Facts.Select(f => f.Places).Where(p => p >= 0)],
            [.. c.Facts.Select(f => f.Rows), .. c.Made, .. c.Closure.Length > 0 ? new[] { c.Closure[9] } : []]),
        Loop or Skip or Unsupported => ([], []),
        WriteBytes c => ([c.Rows], [c.Size]),
        MustEqual c => ([c.Expected, c.Actual], []),
        _ => throw new NotSupportedException(command.GetType().Name),
    };
}
