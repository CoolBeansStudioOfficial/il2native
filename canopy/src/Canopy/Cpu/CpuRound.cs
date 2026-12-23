using Canopy.Parallel;

namespace Canopy.Cpu;

/// <summary>
/// What is known of a round of a loop before it runs. Most rules find nothing in most rounds, and a round that has little to do is as quick as
/// what it does only if everything else costs nothing. So commands that go over no rows are left out, and with them all that only go over what
/// those would have made.
/// </summary>
sealed class CpuRound(Loop loop)
{
    /// <summary>Commands that do nothing together.</summary>
    /// <param name="Rows">The row counts that must all be zero.</param>
    /// <param name="End">The first command after them.</param>
    /// <param name="Made">The row counts that are zero then.</param>
    /// <param name="Empty">The columns that others look into.</param>
    /// <param name="Ends">The columns that no later command needs.</param>
    public sealed record Idle(int[] Rows, int End, int[] Made, int[] Empty, int[] Ends);

    static readonly Idle Never = new([Schedule.One], 0, [], [], []);

    readonly Command[] body = loop.Body;
    readonly Idle?[] known = new Idle?[loop.Body.Length];
    readonly Dictionary<int, int> lastUse = LastUses(loop.Body);

    public Liveness Ends { get; } = new(loop, loop.Body);

    static Dictionary<int, int> LastUses(Command[] body)
    {
        var last = new Dictionary<int, int>();
        for (var i = 0; i < body.Length; i++)
            foreach (var column in Liveness.ColumnsOf(body[i])) last[column] = i;
        return last;
    }

    /// <summary>What can be left out from a command on.</summary>
    public Idle From(int command) => known[command] ??= Find(command);

    Idle Find(int first)
    {
        if (Of(body[first]) is not { } own) return Never;
        var (none, made, columns, end) = (new HashSet<int>(own.Rows), new List<int>(own.Made), new List<int>(own.Writes), first + 1);
        for (; end < body.Length && Of(body[end]) is { } next && next.Rows.All(none.Contains); end++)
        {
            none.UnionWith(next.Made);
            made.AddRange(next.Made);
            columns.AddRange(next.Writes);
        }

        return new([.. own.Rows.Distinct()], end, [.. made], [.. columns.Where(c => lastUse[c] >= end)], [.. Enumerable.Range(first, end - first).SelectMany(Ends.LastUsedBy)]);
    }

    /// <summary>The rows a command goes over, how many it makes of them, and what it writes. Null if it does something even without rows.</summary>
    static (int[] Rows, int[] Made, int[] Writes)? Of(Command command) => command switch
    {
        Apply c => ([c.Rows], [], c.Writes),
        Keep c => ([c.Rows], [c.Kept], [c.Index]),
        Expand c => ([c.Rows], [c.Expanded], [c.Owner, c.Row]),
        Sort c => ([c.Rows], [], [c.Order]),
        Pick c => ([c.Groups], [], [c.Row]),
        RunningTotal c => ([c.Rows], [], [c.Before]),
        Take c => ([c.Rows], [], c.To),
        Concat c => (c.Rows, [c.Total], c.To),
        Produce { Changes.Length: 0 } c => ([c.Rows], [c.Made], c.Writes),
        Tally c => ([c.Rows], [], []),
        Update c => ([c.Rows], [], []),
        _ => null,
    };
}
