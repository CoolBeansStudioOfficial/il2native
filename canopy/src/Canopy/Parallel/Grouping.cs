namespace Canopy.Parallel;

/// <summary>
/// Sorting rows to combine what each group of equal ones has, as one command. The recording finds it where nobody asks for the order of
/// the rows, and so it need not be by sorting.
/// </summary>
/// <param name="Body">The commands that do it by sorting: a sort, the division into groups, and then what is wanted of each group.</param>
sealed record Grouping(Sort Sort, Divide Divide, Command[] Body) : Command
{
    /// <summary>Puts together what belongs together among commands, wherever nothing between needs some of it and is needed for the rest.</summary>
    public static IReadOnlyList<Command> FoundIn(IReadOnlyList<Command> commands)
    {
        IReadOnlyList<Command> result = commands;
        foreach (var sort in commands.OfType<Sort>()) result = Joined(result, sort) ?? result;
        return result;
    }

    /// <summary>
    /// The division of a sort's rows into groups, and what is wanted of each group, if nothing else needs the order of the rows. So it
    /// need not be found by sorting.
    /// </summary>
    public static (Divide Divide, List<Command> Parts)? PartsOf(IReadOnlyList<Command> commands, Sort sort, bool lasts = false)
    {
        if (commands.OfType<Divide>().Where(d => d.Order == sort.Order).ToList() is not [var divide] || divide.Rows != sort.Rows || !divide.Words.AsSpan().SequenceEqual(sort.Words)) return null;
        var parts = commands.Where(c => Of(c, lasts) == (sort.Order, divide.Start)).ToList();
        var others = commands.Where(c => c != sort && c != divide && !parts.Contains(c));
        return parts.Count == 0 || others.SelectMany(Liveness.ColumnsOf).Any(c => c == sort.Order || c == divide.Start) ? null : (divide, parts);

        // The last row of a group is found only where the one who asks can find it.
        static (int Order, int Start)? Of(Command command, bool lasts) => command switch
        {
            Pick c when lasts || !c.Last => (c.Order, c.Start),
            GroupTotal c => (c.Order, c.Start),
            PickBest c => (c.Order, c.Start),
            _ => null,
        };
    }

    static List<Command>? Joined(IReadOnlyList<Command> commands, Sort sort)
    {
        if (PartsOf(commands, sort) is not var (divide, parts)) return null;

        // Whatever comes between and needs what comes of it goes after all of it.
        var whole = new Grouping(sort, divide, [sort, divide, .. parts]) { Rule = parts[0].Rule };
        var (first, last) = (0, commands.Count - 1);
        while (commands[first] != sort) first++;
        while (commands[last] != parts[^1]) last--;
        var (before, after, made) = (new List<Command>(), new List<Command>(), new HashSet<int>(Levels.Needs(whole).Writes));
        for (var i = first; i <= last; i++)
        {
            var command = commands[i];
            if (command == sort || command == divide || parts.Contains(command)) continue;
            if (Levels.IsBoundary(command)) return null;
            var (reads, writes) = Levels.Needs(command);
            if (reads.Overlaps(made) || writes.Overlaps(made))
            {
                after.Add(command);
                made.UnionWith(writes);
            }
            else if (after.Any(a => Levels.Needs(a).Reads.Overlaps(writes)))
            {
                return null;
            }
            else
            {
                before.Add(command);
            }
        }

        // What is wanted of groups may itself come of them.
        if (after.Any(a => Levels.Needs(a).Writes.Overlaps(Levels.Needs(whole).Reads))) return null;
        return [.. commands.Take(first), .. before, whole, .. after, .. commands.Skip(last + 1)];
    }
}
