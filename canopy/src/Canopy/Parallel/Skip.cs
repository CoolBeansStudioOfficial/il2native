namespace Canopy.Parallel;

/// <summary>
/// Commands that all have nothing to do if a row count is zero, as one command. A way that is only taken when a faster one gave up has many of
/// them, and a kernel without rows takes its turn like any other. Only a back end whose card decides what it launches makes one of them.
/// </summary>
/// <param name="Count">The row count.</param>
/// <param name="Body">The commands, in their order.</param>
sealed record Skip(int Count, Command[] Body) : Command
{
    /// <summary>With fewer commands than this, and no loop, deciding costs as much as it saves.</summary>
    const int Least = 8;

    /// <summary>The row counts that the commands would have made, which are zero without them.</summary>
    public IEnumerable<int> Made => Body.SelectMany(c => c is Loop ? [] : CountsMade(c)).Distinct();

    /// <summary>Puts together what has nothing to do if the condition of an <see cref="Either"/> did not hold, wherever nothing else needs to come between.</summary>
    /// <param name="given">The row counts that are there from the start. Those that nobody makes either are always zero.</param>
    public static IReadOnlyList<Command> FoundIn(IReadOnlyList<Command> commands, IEnumerable<int> given)
    {
        var known = commands.SelectMany(AllCountsMade).Concat(given).Append(Schedule.One).ToHashSet();
        var never = commands.OfType<MustEqual>().Select(c => c.Expected).Where(c => !known.Contains(c)).ToHashSet();
        var (done, rest) = (new List<Command>(), commands);
        while (rest.Count > 0)
        {
            var command = rest[0];
            done.Add(command);
            rest = [.. rest.Skip(1)];
            if (command is Either either && After(either, rest, never) is { } ordered) rest = ordered;
        }

        return done;
    }

    /// <summary>The commands after one with those that depend on it as one of them, or null if they are few.</summary>
    static IReadOnlyList<Command>? After(Either either, IReadOnlyList<Command> commands, HashSet<int> never)
    {
        var zero = new HashSet<int>(never) { either.Result };
        var (before, body, after) = (new List<Command>(), new List<Command>(), new List<Command>());
        var (own, later) = (new Uses(), new Uses());
        for (var i = 0; i < commands.Count; i++)
        {
            var command = commands[i];
            if (HasNothing(command, zero) && !later.Meets(command))
            {
                body.Add(command);
                own.Add(command);
            }
            else if (Levels.IsBoundary(command))
            {
                // Nothing moves across it.
                after.AddRange(commands.Skip(i));
                break;
            }
            else if (later.Meets(command) || own.Meets(command))
            {
                after.Add(command);
                later.Add(command);
            }
            else
            {
                before.Add(command);
            }
        }

        if (body.Count < Least && !body.Any(c => c is Loop)) return null;

        // Who reads a column that was not made finds no rows in it. Columns with an entry after their last row have one even then.
        var asked = after.SelectMany(Liveness.ColumnsOf).ToHashSet();
        if (body.Any(c => c is not (Apply or Update or Take or Keep or Sort or Concat or Scatter or Either or Parallel.Count or MustEqual) && Liveness.WrittenBy(c).Any(asked.Contains))) return null;
        return [.. before, new Skip(either.Result, [.. body]) { Rule = body[0].Rule }, .. after];
    }

    /// <summary>Whether a command does nothing if some row counts are zero. Then what it counts is zero too, and is added to them.</summary>
    static bool HasNothing(Command command, HashSet<int> zero)
    {
        var isIdle = command switch
        {
            Apply c => zero.Contains(c.Rows),
            Update c => zero.Contains(c.Rows),
            Parallel.Count c => zero.Contains(c.Rows),
            Keep c => zero.Contains(c.Rows),
            Sort c => zero.Contains(c.Rows),
            Divide c => zero.Contains(c.Rows),
            Expand c => zero.Contains(c.Rows),
            Take c => zero.Contains(c.Rows),
            Compact c => zero.Contains(c.Rows),
            RunningTotal c => zero.Contains(c.Rows),
            Pick c => zero.Contains(c.Groups),
            PickBest c => zero.Contains(c.Rows) && zero.Contains(c.Groups),
            GroupTotal c => zero.Contains(c.Rows) && zero.Contains(c.Groups),
            Grouping c => zero.Contains(c.Sort.Rows),
            Gather c => zero.Contains(c.Rows) && zero.Contains(c.Places),
            Scatter c => zero.Contains(c.Rows) && zero.Contains(c.Places),
            Concat c => c.Rows.All(zero.Contains),
            Either c => zero.Contains(c.Rows) || (c.IfNone != true && zero.Contains(c.Condition)),
            MustEqual c => zero.Contains(c.Expected) && zero.Contains(c.Actual),
            Loop c => IsIdle(c),
            _ => false,
        };
        if (isIdle && command is not Loop) zero.UnionWith(CountsMade(command));
        return isIdle;

        // What a round hands to the next has no rows either.
        bool IsIdle(Loop loop)
        {
            var within = new HashSet<int>(zero);
            foreach (var one in loop.Body)
            {
                if (one is Break) continue;
                if (one is Carry carry)
                {
                    if (!carry.CountsFrom.All(within.Contains)) return false;
                    within.UnionWith(carry.CountsTo);
                }
                else if (!HasNothing(one, within)) return false;
            }

            zero.UnionWith(within);
            return true;
        }
    }

    static IEnumerable<int> AllCountsMade(Command command) => command is Loop loop ? loop.Body.SelectMany(AllCountsMade) : CountsMade(command);

    static IEnumerable<int> CountsMade(Command command) => Levels.Needs(command).Writes.Where(w => w % 2 != 0).Select(w => w / 2);

    /// <summary>What some commands read and write.</summary>
    sealed class Uses
    {
        readonly HashSet<int> reads = [], writes = [];

        public void Add(Command command)
        {
            var (read, written) = Of(command);
            reads.UnionWith(read);
            writes.UnionWith(written);
        }

        /// <summary>Whether a command has to stay on its side of these.</summary>
        public bool Meets(Command command)
        {
            var (read, written) = Of(command);
            return writes.Overlaps(read) || writes.Overlaps(written) || reads.Overlaps(written);
        }

        static (HashSet<int> Reads, HashSet<int> Writes) Of(Command command)
        {
            if (command is not Loop loop) return Levels.Needs(command);
            var (reads, writes) = (new HashSet<int>(), new HashSet<int>());
            foreach (var one in loop.Body)
            {
                var (read, written) = Of(one);
                reads.UnionWith(read);
                writes.UnionWith(written);
            }

            return (reads, writes);
        }
    }
}
