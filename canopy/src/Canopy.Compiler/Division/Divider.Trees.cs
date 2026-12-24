using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Rounds = Canopy.Parallel.Rounds;

namespace Canopy.Compiler.Division;

/// <summary>
/// Trees and sequences. What a row does to a state is stored as a map: the state it makes from each state there is.
/// Maps of neighbouring rows are joined into maps of twice as many, so the number of rounds grows with the logarithm of
/// the number of rows and not with the depth of the tree.
/// </summary>
sealed partial class Divider
{
    /// <summary>Enough rounds to follow a chain through every row a table can have, when each doubles the distance.</summary>
    const int Doublings = 32;

    /// <summary>The values a state can have, numbered.</summary>
    sealed class States(Layouts layouts, PlanType type)
    {
        /// <summary>The values of each leaf.</summary>
        readonly IReadOnlyList<(Primitive Kind, IReadOnlyList<string> Values)> leaves = [.. LeavesOf(layouts, type)];

        public int Count => leaves.Aggregate(1, (count, leaf) => count * leaf.Values.Count);

        /// <summary>Every value, as the 64-bit numbers of its leaves.</summary>
        public IReadOnlyList<IReadOnlyList<string>> Values => leaves.Aggregate(
            (IReadOnlyList<IReadOnlyList<string>>)[[]],
            (before, leaf) => [.. before.SelectMany(b => leaf.Values.Select(v => (IReadOnlyList<string>)[.. b, v switch { "true" => "1L", "false" => "0L", _ => leaf.Kind == Primitive.U64 ? $"unchecked((long){v}ul)" : v + "L" }]))]);

        static IEnumerable<(Primitive, IReadOnlyList<string>)> LeavesOf(Layouts layouts, PlanType type) =>
            layouts.Structure(type) is { } structure ? structure.Fields.SelectMany(f => LeavesOf(layouts, f.Type))
            : type is NamedType named ? [(layouts.Leaves(type)[0], [.. layouts.Enumeration(named).Values.Select(v => v.Number).Distinct()])]
            : [(Primitive.Bool, ["false", "true"])];

        /// <summary>Every value, for computing with it while compiling. Null if a number is too large for that.</summary>
        public IReadOnlyList<object>? Known(Layouts layouts)
        {
            IReadOnlyList<object>? Of(PlanType part)
            {
                if (layouts.Structure(part) is { } structure)
                {
                    IReadOnlyList<object[]>? all = [[]];
                    foreach (var field in structure.Fields)
                    {
                        var values = Of(field.Type);
                        all = values is null || all is null ? null : [.. all.SelectMany(a => values.Select(v => (object[])[.. a, v]))];
                    }

                    return all;
                }

                if (part is not NamedType named) return [false, true];
                var numbers = layouts.Enumeration(named).Values.Select(v => v.Number).Distinct().ToList();
                return numbers.All(n => long.TryParse(n, out _)) ? [.. numbers.Select(n => (object)long.Parse(n, System.Globalization.CultureInfo.InvariantCulture))] : null;
            }

            return Of(type);
        }

        public Leaf NumberOf(KernelWriter w, Value value)
        {
            var number = w.Int(0);
            for (var i = 0; i < leaves.Count; i++)
            {
                var digit = w.Int(0);
                for (var j = 1; j < leaves[i].Values.Count; j++)
                    digit = w.If(w.Op(BinaryKind.Equal, value.Leaves[i], w.Constant(leaves[i].Kind, leaves[i].Values[j])), w.Int(j), digit);
                number = i == 0 ? digit : w.Op(BinaryKind.Add, w.Op(BinaryKind.Multiply, number, w.Int(leaves[i].Values.Count)), digit);
            }

            return number;
        }

        public Value ValueOf(KernelWriter w, Leaf number)
        {
            var values = new Leaf[leaves.Count];
            for (var i = leaves.Count - 1; i >= 0; i--)
            {
                var (kind, all) = leaves[i];
                var digit = i == 0 ? number : w.Op(BinaryKind.Remainder, number, w.Int(all.Count));
                if (i > 0) number = w.Op(BinaryKind.Divide, number, w.Int(all.Count));
                values[i] = w.Constant(kind, all[0]);
                for (var j = 1; j < all.Count; j++) values[i] = w.If(w.Op(BinaryKind.Equal, digit, w.Int(j)), w.Constant(kind, all[j]), values[i]);
            }

            return new(type, values);
        }
    }

    Frame Table(string table, params Local[] rows) =>
        new(layouts.Tables[table].Rows, rows.ToDictionary(r => r.Id, r => new Source(r.Type, [])));

    int Links(Frame rows, Expr next)
    {
        var link = Column();
        Apply(rows, [link], w => w.Store([link], w.Evaluate(next)));
        return link;
    }

    Rounds DoublingsIn(string table) => layouts.Tables[table].Table is InputTable ? Rounds.DoublingsInInput : Rounds.Doublings;

    void Loop(int limit, Rounds rounds, Action body)
    {
        var before = commands;
        (commands, outside) = ([], before);
        body();
        var round = commands;
        (commands, outside) = (before, null);
        commands.Add(new(CommandKind.Loop, -1, now, [limit, rounds], round));
    }

    /// <summary>How many rows have a flag that is true of them.</summary>
    int CountOf(int rows, Func<KernelWriter, Leaf> flag)
    {
        return CountOf([(rows, w => flag(w))])[0];
    }

    /// <summary>The same for several parts at once.</summary>
    IReadOnlyList<int> CountOf(IReadOnlyList<(int Rows, Func<KernelWriter, Leaf> Flag)> parts)
    {
        // A workgroup has 64 members to add up its numbers.
        if (parts.Count > 64) return [.. CountOf([.. parts.Take(64)]), .. CountOf([.. parts.Skip(64)])];
        var (all, numbers, results) = (parts.Count == 1 ? parts[0].Rows : Count(), Column(), parts.Select(_ => Count()).ToList());
        if (parts.Count > 1)
            foreach (var part in parts) Command(CommandKind.Tally, all, part.Rows);
        var bodies = parts.Select((p, i) => (p.Rows, (Action<KernelWriter>)(w => w.CountRow(p.Flag(w), numbers, i)))).ToList();
        var (reads, looked) = isGpu ? card.AddCount(bodies, numbers, all) : cpu.AddSweep(bodies, [numbers], isCount: true);
        Command(CommandKind.Count, kernels++, all, reads, looked, numbers, results);
        return results;
    }

    static Leaf IsRow(KernelWriter w, Leaf row) => w.Op(BinaryKind.GreaterOrEqual, row, w.Int(0));

    /// <summary>
    /// Follows links to their ends. In each round a row takes over what the row it links to has gathered, and then
    /// links to where that one did.
    /// </summary>
    /// <param name="table">What the rows are of. No chain is longer than it has rows.</param>
    /// <param name="join">Stores what a row and the one it links to have together, or what it has if it links to none.</param>
    /// <returns>The links that are left, all of them -1 unless they form a loop.</returns>
    int Follow(string table, int rows, int link, IReadOnlyList<int> gathered, int scale, Action<KernelWriter, Leaf, Leaf, IReadOnlyList<int>> join)
    {
        // The first links are needed later, so the rounds change a copy.
        var links = Column();
        Apply(new(rows, NoVariables), [links], w => w.Store(links, w.Column(link)));
        Loop(Doublings, DoublingsIn(table), () =>
        {
            Command(CommandKind.Break, new List<int> { CountOf(rows, w => IsRow(w, w.Column(links))) });
            var next = Column();
            var together = gathered.Select(_ => Column()).ToList();
            Apply(new(rows, NoVariables), [next], w =>
            {
                var to = w.Column(links);
                w.Store(next, w.If(IsRow(w, to), w.ColumnAtOrNothing(links, to), w.Int(-1)));
            });
            if (together.Count > 0)
            {
                Apply(new(rows, NoVariables), together, w =>
                {
                    var to = w.Column(links);
                    join(w, to, IsRow(w, to), together);
                }, scale);
            }

            Command(CommandKind.Carry, new List<int> { next }.Concat(together), new List<int> { links }.Concat(gathered), new List<int>(), new List<int>());
        });
        return links;
    }

    static string FormsLoop(string table) => $"References between rows of {Reading.ProgramReader.LastName(table)} form a loop.";

    void RequireNoLoop(string table, int rows, Func<KernelWriter, Leaf> isInLoop) =>
        RequireNone(rows, isInLoop, FormsLoop(table));

    void RequireNone(int rows, Func<KernelWriter, Leaf> isBroken, string problem) => Command(CommandKind.MustEqual, never, CountOf(rows, isBroken), problem);

    /// <summary>The state after each row, as the map from the state its chain begins with.</summary>
    (int Map, int Left) MapsAlong(string table, Frame rows, int link, Transition step, States states)
    {
        var map = Column();
        Apply(rows, [map], w =>
        {
            for (var s = 0; s < states.Count; s++)
                w.Store(map, states.NumberOf(w, w.Assume([(step.State.Id, states.ValueOf(w, w.Int(s)))], step.Result)), states.Count, s);
        }, states.Count);
        var left = Follow(table, rows.Rows, link, [map], states.Count, (w, to, isLinked, together) =>
        {
            for (var s = 0; s < states.Count; s++)
            {
                var before = w.If(isLinked, w.ColumnAtOrNothing(map, Entry(w, to, states.Count, w.Int(s))), w.Int(s));
                w.Store(together[0], w.ColumnAt(map, Entry(w, w.Here, states.Count, before)), states.Count, s);
            }
        });
        return (map, left);
    }

    static Leaf Entry(KernelWriter w, Leaf row, int scale, Leaf state) =>
        w.Op(BinaryKind.Add, w.Op(BinaryKind.Multiply, row, w.Int(scale)), state);

    /// <summary>Stores the states before and after each row, if they are needed.</summary>
    void Give(Frame rows, HashSet<int> needed, States states, Local before, Local after, Func<KernelWriter, (Leaf Before, Leaf After)> numbers)
    {
        var wanted = new[] { before, after }.Where(l => needed.Contains(l.Id)).ToList();
        if (wanted.Count == 0) return;
        var columns = wanted.Select(l => ColumnsFor(l.Type)).ToList();
        Apply(rows, [.. columns.SelectMany(c => c)], w =>
        {
            var (first, second) = numbers(w);
            for (var i = 0; i < wanted.Count; i++) w.Store(columns[i], states.ValueOf(w, wanted[i] == before ? first : second));
        });
        for (var i = 0; i < wanted.Count; i++) rows.Variables[wanted[i].Id] = new(wanted[i].Type, columns[i]);
    }

    Frame Divide(SolveSequence sequence, HashSet<int> needed)
    {
        var input = Rows(sequence.Input, With(needed, sequence.Range, sequence.Start));
        var (first, count) = (Column(), Column());
        var table = layouts.Tables[((RefType)sequence.Row.Type).Table];
        Apply(input, [first, count], w =>
        {
            if (sequence.Range is not null)
            {
                w.Store([first, count], w.Evaluate(sequence.Range));
                return;
            }

            w.Store(first, w.Int(0));
            w.Store(count, w.RowCount(table.Rows));
        });
        var (rows, owner, row) = Expand(first, count, input.Rows);
        var result = Gather(input, owner, rows, With(needed, sequence.Start));
        result.Variables[sequence.Row.Id] = result.Variables[sequence.Step.Row.Id] = new(sequence.Row.Type, [row]);

        // Each row follows the one before it, unless that is in another sequence.
        var link = Column();
        Apply(result, [link], w =>
        {
            var before = w.Op(BinaryKind.Subtract, w.Here, w.Int(1));
            var isSame = w.Op(BinaryKind.And, IsRow(w, before), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(owner, before), w.Column(owner)));
            w.Store(link, w.If(isSame, before, w.Int(-1)));
        });
        var states = new States(layouts, sequence.Start.Type);
        var (map, _) = MapsAlong(((RefType)sequence.Row.Type).Table, result, link, sequence.Step, states);
        Give(result, needed, states, sequence.Before, sequence.After, w => Along(w, map, link, states, w.Evaluate(sequence.Start)));
        return result;
    }

    static (Leaf Before, Leaf After) Along(KernelWriter w, int map, int link, States states, Value start)
    {
        var (first, above) = (states.NumberOf(w, start), w.Column(link));
        var before = w.If(IsRow(w, above), w.ColumnAtOrNothing(map, Entry(w, above, states.Count, first)), first);
        return (before, w.ColumnAt(map, Entry(w, w.Here, states.Count, first)));
    }

    /// <summary>Requires that a count of loops is zero.</summary>
    void RequireNoLoops(string table, int loops) =>
        Command(CommandKind.MustEqual, never, loops, FormsLoop(table));

    /// <summary>Columns for the state before each row, if it is needed, and after it.</summary>
    (IReadOnlyList<int> Before, IReadOnlyList<int> After) StatesOf(Frame rows, HashSet<int> needed, Local before, Local after)
    {
        var (first, second) = (needed.Contains(before.Id) ? ColumnsFor(before.Type) : [], ColumnsFor(after.Type));
        if (first.Count > 0) rows.Variables[before.Id] = new(before.Type, first);
        if (needed.Contains(after.Id)) rows.Variables[after.Id] = new(after.Type, second);
        return (first, second);
    }

    /// <summary>
    /// The states if there are so few that several cores may divide a chain, by making every step for each of them. With any
    /// more, one core that goes along the chain is as fast.
    /// </summary>
    static States? StatesInParts(Layouts layouts, PlanType type)
    {
        const int Most = 8;
        var states = new States(layouts, type);
        return states.Count <= Most ? states : null;
    }

    /// <summary>Stores the states of rows that several cores divided in the columns there are.</summary>
    void Replace(Frame rest, States states, IReadOnlyList<int> before, IReadOnlyList<int> after, Func<KernelWriter, (Leaf Before, Leaf After)> numbers) =>
        Command(CommandKind.Update, AddUpdate(rest, [.. before, .. after], w =>
        {
            var (first, second) = numbers(w);
            if (before.Count > 0) w.StoreAt(before, w.Parts(states.ValueOf(w, first)), w.Current);
            w.StoreAt(after, w.Parts(states.ValueOf(w, second)), w.Current);
        }));

    Frame DivideOnce(SolveDown down, HashSet<int> needed)
    {
        var rows = Table(down.Table, down.ParentRow, down.Step.Row, down.Row);
        var link = Links(rows, down.Parent);
        var (before, after) = StatesOf(rows, needed, down.Before, down.After);
        var (done, loops) = (Column(), Count());
        var (reads, looked) = cpu.AddClimb(
            link, done, after, [.. before, .. after], layouts.Leaves(down.Start.Type), w => [.. w.Evaluate(down.Start).Leaves.Select(w.Keep)],
            (w, state) =>
            {
                w.Bind(rows.Variables);
                w.Store(before, new Value(down.Before.Type, state));
                var next = w.Assume([(down.Step.State.Id, new(down.Before.Type, state))], down.Step.Result);
                w.Store(after, next);
                return next.Leaves;
            });
        var states = StatesInParts(layouts, down.Start.Type);
        var left = states is null ? -1 : Count();
        Command(CommandKind.Climb, kernels++, rows.Rows, reads, looked, link, done, before.Concat(after), loops, left);
        RequireNoLoops(down.Table, loops);
        if (states is null) return rows;
        var rest = new Frame(RowsIf(rows.Rows, left), rows.Variables);
        var known = SolveInParts(down, rest, link, states);
        Replace(rest, states, before, after, w => Around(w, down, link, known, states));
        return rows;
    }

    Frame DivideOnce(Follow follow, HashSet<int> needed)
    {
        var rows = Table(follow.Table, follow.From, follow.Row);
        var link = Links(rows, follow.Next);
        var (end, steps, done, loops) = (Column(), Column(), Column(), Count());
        var (reads, looked) = cpu.AddClimb(
            link, done, [end, steps], [end, steps], [Primitive.I32, Primitive.I32], w => [w.Int(-1), w.Int(-1)],
            (w, known) =>
            {
                var isLast = w.Op(BinaryKind.Less, known[0], w.Int(0));
                var (last, count) = (w.If(isLast, w.Here, known[0]), w.Op(BinaryKind.Add, known[1], w.Int(1)));
                w.Store(end, last);
                w.Store(steps, count);
                return [last, count];
            });
        var left = Count();
        Command(CommandKind.Climb, kernels++, rows.Rows, reads, looked, link, done, new List<int> { end, steps }, loops, left);
        RequireNoLoops(follow.Table, loops);
        var rest = RowsIf(rows.Rows, left);
        var (restEnd, restSteps, _) = Ends(follow.Table, rest, link);
        RequireNoLoop(follow.Table, rest, w => w.Op(BinaryKind.Less, w.Column(restEnd), w.Int(0)));
        Command(CommandKind.Update, AddUpdate(new(rest, NoVariables), [end, steps], w => w.StoreAt([end, steps], [w.Column(restEnd), w.Column(restSteps)], w.Current)));
        rows.Variables[follow.End.Id] = new(follow.End.Type, [end]);
        rows.Variables[follow.Steps.Id] = new(follow.Steps.Type, [steps]);
        return rows;
    }

    /// <summary>
    /// What two states of children are together, by their numbers, and the number of the start. But only if children may be
    /// combined in any order and grouping, which is tried for all states there are.
    /// </summary>
    internal static (IReadOnlyList<int> Combined, int Start)? AnyOrder(Layouts layouts, SolveUp up)
    {
        if (StatesInParts(layouts, up.Start.Type) is not { } states) return null;
        var finite = new Solving.Finite(layouts);
        if (states.Known(layouts) is not { } values || finite.Of(up.Start) is not { } first) return null;
        int NumberOf(object? value) => value is null ? -1 : values.ToList().FindIndex(v => Solving.Finite.AreEqual(v, value));
        var n = values.Count;
        var all = Enumerable.Range(0, n).ToList();
        var start = NumberOf(first);
        int[] combined = [.. all.SelectMany(a => all.Select(b => NumberOf(finite.Of(up.Combined, (up.SoFar.Id, values[a]), (up.Child.Id, values[b])))))];
        int Both(int a, int b) => combined[a * n + b];
        return start >= 0 && combined.All(c => c >= 0) && all.All(a => Both(start, a) == a && all.All(b => Both(a, b) == Both(b, a) && all.All(c => Both(Both(a, b), c) == Both(a, Both(b, c)))))
            ? (combined, start) : null;
    }

    Frame DivideOnce(SolveUp up, HashSet<int> needed)
    {
        var rows = Table(up.Table, up.ParentRow, up.Step.Row, up.Row);
        var link = Links(rows, up.Parent);
        if (StatesInParts(layouts, up.Start.Type) is { } few && AnyOrder(layouts, up) is { } laws)
        {
            var (first, second) = StatesOf(rows, needed, up.Before, up.After);
            var (words, inLoop) = (Column(), Count());
            var (read, counted) = cpu.AddRise(link, words, [.. first, .. needed.Contains(up.After.Id) ? second : []], few.Count, laws.Combined, laws.Start, (w, state) =>
            {
                w.Bind(rows.Variables);
                var below = few.ValueOf(w, state);
                w.Store(first, below);
                var next = w.Assume([(up.Step.State.Id, below)], up.Step.Result);
                if (needed.Contains(up.After.Id)) w.Store(second, next);
                return few.NumberOf(w, next);
            });
            Command(CommandKind.Rise, kernels++, rows.Rows, read, counted, link, words, laws.Start, first.Concat(second), inLoop);
            RequireNoLoops(up.Table, inLoop);
            return rows;
        }

        var (start, members, waits, loops) = (Column(), Column(), Column(), Count());
        Command(CommandKind.Gather, link, RowNumber, rows.Rows, rows.Rows, start, members);
        var (before, after) = StatesOf(rows, needed, up.Before, up.After);
        Value Of(IReadOnlyList<Leaf> leaves) => new(up.Start.Type, leaves);
        var (reads, looked) = cpu.AddAscend(
            link, waits, start, members, after, [.. before, .. after], layouts.Leaves(up.Start.Type), w => [.. w.Evaluate(up.Start).Leaves.Select(w.Keep)],
            (w, soFar, child) => w.Assume([(up.SoFar.Id, Of(soFar)), (up.Child.Id, Of(child))], up.Combined).Leaves,
            (w, state) =>
            {
                w.Bind(rows.Variables);
                w.Store(before, Of(state));
                w.Store(after, w.Assume([(up.Step.State.Id, Of(state))], up.Step.Result));
            });
        Command(CommandKind.Ascend, kernels++, rows.Rows, reads, looked, link, start, members, waits, before.Concat(after), loops);
        RequireNoLoops(up.Table, loops);
        return rows;
    }

    int MarksOnce(Visit visit, Frame rows)
    {
        var link = Links(rows, visit.Next);
        var (starts, marks, loops) = (Column(), Column(), Count());
        Apply(rows, [starts], w => w.Store(starts, w.Evaluate(visit.Starts).Only));
        Command(CommandKind.Walk, starts, link, rows.Rows, marks, loops);
        RequireNoLoops(visit.Table, loops);
        return marks;
    }

    Frame Divide(SolveDown down, HashSet<int> needed) => isGpu ? DivideInParts(down, needed) : DivideOnce(down, needed);

    Frame Divide(Follow follow, HashSet<int> needed) => isGpu ? DivideInParts(follow, needed) : DivideOnce(follow, needed);

    Frame Divide(Visit visit, HashSet<int> needed)
    {
        var rows = Table(visit.Table, visit.From, visit.Row);
        var (kept, index) = Keep(Marks(visit, rows), rows.Rows);
        return Gather(rows, index, kept, needed);
    }

    /// <summary>Whether each row is visited.</summary>
    int Marks(Visit visit, Frame rows) => isGpu ? MarksInParts(visit, rows) : MarksOnce(visit, rows);

    Frame Divide(SolveUp up, HashSet<int> needed) => isGpu ? DivideInParts(up, needed) : DivideOnce(up, needed);
}
