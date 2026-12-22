using Canopy.Compiler.Plan;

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

    void Loop(int limit, bool isInInput, Action body)
    {
        var before = commands;
        (commands, outside) = ([], before);
        body();
        var round = commands;
        (commands, outside) = (before, null);
        commands.Add($"new global::Canopy.Parallel.Loop({limit}, {(isInInput ? "true" : "false")}, [\n    {string.Join(",\n    ", round)}])");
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
            foreach (var part in parts) Command("Tally", all, part.Rows);
        var bodies = parts.Select((p, i) => (p.Rows, (Action<KernelWriter>)(w => w.CountRow(p.Flag(w), numbers, i)))).ToList();
        var (reads, looked) = isGpu ? webGpu.AddSweep(bodies, [numbers], all, isCount: true) : cpu.AddSweep(bodies, [numbers], isCount: true);
        Command("Count", kernels++, all, reads, looked, numbers, results);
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
        Loop(Doublings, layouts.Tables[table].Table is InputTable, () =>
        {
            Command("Break", new List<int> { CountOf(rows, w => IsRow(w, w.Column(links))) });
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

            Command("Carry", new List<int> { next }.Concat(together), new List<int> { links }.Concat(gathered), new List<int>(), new List<int>());
        });
        return links;
    }

    void RequireNoLoop(string table, int rows, Func<KernelWriter, Leaf> isInLoop) =>
        RequireNone(rows, isInLoop, $"References between rows of {Reading.ProgramReader.LastName(table)} form a loop.");

    void RequireNone(int rows, Func<KernelWriter, Leaf> isBroken, string problem) => Command("MustEqual", never, CountOf(rows, isBroken), $"\"{problem}\"");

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
        Command("MustEqual", never, loops, $"\"References between rows of {Reading.ProgramReader.LastName(table)} form a loop.\"");

    /// <summary>Columns for the state before each row, if it is needed, and after it.</summary>
    (IReadOnlyList<int> Before, IReadOnlyList<int> After) StatesOf(Frame rows, HashSet<int> needed, Local before, Local after)
    {
        var (first, second) = (needed.Contains(before.Id) ? ColumnsFor(before.Type) : [], ColumnsFor(after.Type));
        if (first.Count > 0) rows.Variables[before.Id] = new(before.Type, first);
        if (needed.Contains(after.Id)) rows.Variables[after.Id] = new(after.Type, second);
        return (first, second);
    }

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
        Command("Climb", kernels++, rows.Rows, reads, looked, link, done, before.Concat(after), loops);
        RequireNoLoops(down.Table, loops);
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
        Command("Climb", kernels++, rows.Rows, reads, looked, link, done, new List<int> { end, steps }, loops);
        RequireNoLoops(follow.Table, loops);
        rows.Variables[follow.End.Id] = new(follow.End.Type, [end]);
        rows.Variables[follow.Steps.Id] = new(follow.Steps.Type, [steps]);
        return rows;
    }

    Frame DivideOnce(SolveUp up, HashSet<int> needed)
    {
        var rows = Table(up.Table, up.ParentRow, up.Step.Row, up.Row);
        var link = Links(rows, up.Parent);
        var (start, members, order, loops) = (Column(), Column(), Column(), Count());
        Command("Gather", link, RowNumber, rows.Rows, rows.Rows, start, members, true);
        var (before, after) = StatesOf(rows, needed, up.Before, up.After);
        Value Of(IReadOnlyList<Leaf> leaves) => new(up.Start.Type, leaves);
        var (reads, looked) = cpu.AddDescend(
            order, start, members, after, [.. before, .. after], layouts.Leaves(up.Start.Type), w => [.. w.Evaluate(up.Start).Leaves.Select(w.Keep)],
            (w, soFar, child) => w.Assume([(up.SoFar.Id, Of(soFar)), (up.Child.Id, Of(child))], up.Combined).Leaves,
            (w, state) =>
            {
                w.Bind(rows.Variables);
                w.Store(before, Of(state));
                w.Store(after, w.Assume([(up.Step.State.Id, Of(state))], up.Step.Result));
            });
        Command("Descend", kernels++, rows.Rows, reads, looked, link, start, members, order, before.Concat(after), loops);
        RequireNoLoops(up.Table, loops);
        return rows;
    }

    Frame DivideOnce(Visit visit, HashSet<int> needed)
    {
        var rows = Table(visit.Table, visit.From, visit.Row);
        var link = Links(rows, visit.Next);
        var (starts, marks, loops) = (Column(), Column(), Count());
        Apply(rows, [starts], w => w.Store(starts, w.Evaluate(visit.Starts).Only));
        Command("Walk", starts, link, rows.Rows, marks, loops);
        RequireNoLoops(visit.Table, loops);
        var (kept, index) = Keep(marks, rows.Rows);
        return Gather(rows, index, kept, needed);
    }

    Frame Divide(SolveDown down, HashSet<int> needed)
    {
        if (isMerged && !isGpu) return DivideOnce(down, needed);
        var rows = Table(down.Table, down.ParentRow, down.Step.Row, down.Row);
        var link = Links(rows, down.Parent);
        var states = new States(layouts, down.Start.Type);
        var (map, left) = MapsAlong(down.Table, rows, link, down.Step, states);
        RequireNoLoop(down.Table, rows.Rows, w => IsRow(w, w.Column(left)));
        Give(rows, needed, states, down.Before, down.After, w => Along(w, map, link, states, w.Evaluate(down.Start)));
        return rows;
    }

    Frame Divide(Follow follow, HashSet<int> needed)
    {
        if (isMerged && !isGpu) return DivideOnce(follow, needed);
        var rows = Table(follow.Table, follow.From, follow.Row);
        var link = Links(rows, follow.Next);
        var (end, steps) = (Column(), Column());
        Apply(rows, [end, steps], w =>
        {
            var next = w.Column(link);
            w.Store(end, w.If(IsRow(w, next), next, w.Here));
            w.Store(steps, w.If(IsRow(w, next), w.Int(1), w.Int(0)));
        });
        var left = Follow(follow.Table, rows.Rows, link, [end, steps], 1, (w, to, isLinked, together) =>
        {
            w.Store(together[0], w.If(isLinked, w.ColumnAtOrNothing(end, to), w.Column(end)));
            w.Store(together[1], w.If(isLinked, w.Op(BinaryKind.Add, w.Column(steps), w.ColumnAtOrNothing(steps, to)), w.Column(steps)));
        });
        RequireNoLoop(follow.Table, rows.Rows, w => IsRow(w, w.Column(left)));
        rows.Variables[follow.End.Id] = new(follow.End.Type, [end]);
        rows.Variables[follow.Steps.Id] = new(follow.Steps.Type, [steps]);
        return rows;
    }

    Frame Divide(Visit visit, HashSet<int> needed)
    {
        if (isMerged && !isGpu) return DivideOnce(visit, needed);
        var rows = Table(visit.Table, visit.From, visit.Row);
        var link = Links(rows, visit.Next);
        var starts = Column();
        Apply(rows, [starts], w => w.Store(starts, w.Evaluate(visit.Starts).Only));

        // A loop that no chain enters does no harm. Without its links, the rest is a forest.
        var left = Follow(visit.Table, rows.Rows, link, [], 1, (_, _, _, _) => { });
        RequireNoLoop(visit.Table, rows.Rows, w => w.Op(BinaryKind.And, w.Column(starts, Primitive.Bool), IsRow(w, w.Column(left))));
        var links = Column();
        Apply(rows, [links], w => w.Store(links, w.If(IsRow(w, w.Column(left)), w.Int(-1), w.Column(link))));

        // A row is visited if it is a start, or if a row that leads to it is.
        Leaf Either(KernelWriter w, Leaf a, Leaf b) => w.If(w.Op(BinaryKind.Or, w.Op(BinaryKind.Equal, a, w.Int(1)), w.Op(BinaryKind.Equal, b, w.Int(1))), w.Int(1), w.Int(0));
        Leaf Start(KernelWriter w) => w.If(w.Column(starts, Primitive.Bool), w.Int(1), w.Int(0));
        var (child, known) = Upwards(rows, links, 2, w => w.Int(0), (w, before, below) => Either(w, before, Either(w, below, Start(w))));
        var flags = Column();
        Apply(rows, [flags], w => w.Store(flags, w.Op(BinaryKind.Equal, Either(w, Start(w), Below(w, child, known, w.Int(0))), w.Int(1))));
        var (kept, index) = Keep(flags, rows.Rows);
        return Gather(rows, index, kept, needed);
    }

    Frame Divide(SolveUp up, HashSet<int> needed)
    {
        if (isMerged && !isGpu) return DivideOnce(up, needed);
        var rows = Table(up.Table, up.ParentRow, up.Step.Row, up.Row);
        var link = Links(rows, up.Parent);
        var left = Follow(up.Table, rows.Rows, link, [], 1, (_, _, _, _) => { });
        RequireNoLoop(up.Table, rows.Rows, w => IsRow(w, w.Column(left)));
        var states = new States(layouts, up.Start.Type);
        Leaf Start(KernelWriter w) => states.NumberOf(w, w.Evaluate(up.Start));
        Value After(KernelWriter w, Leaf below) => w.Assume([(up.Step.State.Id, states.ValueOf(w, below))], up.Step.Result);
        var (child, known) = Upwards(rows, link, states.Count, Start, (w, before, below) =>
        {
            var after = After(w, below);
            return states.NumberOf(w, w.Assume([(up.SoFar.Id, states.ValueOf(w, before)), (up.Child.Id, after)], up.Combined));
        });
        Give(rows, needed, states, up.Before, up.After, w =>
        {
            var below = Below(w, child, known, Start(w));
            return (below, states.NumberOf(w, After(w, below)));
        });
        return rows;
    }

    /// <summary>The state of all children of a row together.</summary>
    static Leaf Below(KernelWriter w, int child, int known, Leaf start)
    {
        var last = w.Column(child);
        return w.If(IsRow(w, last), w.ColumnAtOrNothing(known, last), start);
    }

    /// <summary>
    /// Finds for each row the state of its siblings up to and with itself. That needs two others: the sibling before it,
    /// and its own last child. In each round, a row that knows both is finished, a row that knows one becomes a map
    /// from the other, and a map from a map becomes one map. So both wide and deep trees shrink fast.
    /// </summary>
    /// <param name="node">The state from the one of the siblings before and the one of the children.</param>
    /// <returns>The last child of each row or -1, and the state of each row.</returns>
    (int Child, int Known) Upwards(Frame rows, int link, int states, Func<KernelWriter, Leaf> start, Func<KernelWriter, Leaf, Leaf, Leaf> node)
    {
        var plain = new Frame(rows.Rows, NoVariables);
        var hasParent = Column();
        Apply(plain, [hasParent], w => w.Store(hasParent, IsRow(w, w.Column(link))));
        var (kept, index) = Keep(hasParent, rows.Rows);
        var parents = Take(index, kept, [link]);
        var order = Sort(parents, kept);
        var (families, first) = Groups(parents, order, kept);
        var last = Pick(order, first, families, last: true);
        var (child, sibling, before) = (Column(), Column(), Column());
        Command("Scatter", Take(last, families, parents)[0], Take(last, families, [index])[0], families, rows.Rows, child, -1);
        var sorted = Take(order, kept, [index, parents[0]]);
        Apply(new(kept, NoVariables), [before], w =>
        {
            var place = w.Op(BinaryKind.Subtract, w.Here, w.Int(1));
            var isSame = w.Op(BinaryKind.And, IsRow(w, place), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(sorted[1], place), w.Column(sorted[1])));
            w.Store(before, w.If(isSame, w.ColumnAtOrNothing(sorted[0], place), w.Int(-1)));
        });
        Command("Scatter", sorted[0], before, kept, rows.Rows, sibling, -1);

        // The state if it is known, the row that a map is from if there is one, and the map.
        var (known, from, map) = (Column(), Column(), Column());
        Apply(plain, [known, from], w =>
        {
            w.Store(known, w.Int(-1));
            w.Store(from, w.Int(-1));
        });
        Apply(plain, [map], w =>
        {
            for (var s = 0; s < states; s++) w.Store(map, w.Int(0), states, s);
        }, states);
        Loop(0, false, () =>
        {
            Command("Break", new List<int> { CountOf(rows.Rows, w => w.Op(BinaryKind.Less, w.Column(known), w.Int(0))) });
            var (nextKnown, nextFrom, nextMap) = (Column(), Column(), Column());
            Apply(rows, [nextMap], w =>
            {
                var (isMap, isFromMap) = (IsRow(w, w.Column(from)), IsRow(w, FromOf(w)));
                var (a, b) = Inputs(w);
                for (var s = 0; s < states; s++)
                {
                    var number = w.Int(s);
                    var made = node(w, w.If(IsRow(w, a), a, number), w.If(IsRow(w, b), b, number));
                    var through = w.If(isFromMap, w.ColumnAtOrNothing(map, Entry(w, w.Column(from), states, number)), number);
                    w.Store(nextMap, w.If(isMap, w.ColumnAtOrNothing(map, Entry(w, w.Here, states, through)), made), states, s);
                }
            }, states);
            Apply(rows, [nextKnown, nextFrom], w =>
            {
                var (isKnown, isMap) = (IsRow(w, w.Column(known)), IsRow(w, w.Column(from)));
                var (a, b) = Inputs(w);
                var (hasA, hasB) = (IsRow(w, a), IsRow(w, b));

                // With both, every state the map is asked for gives the same.
                var made = w.If(w.Op(BinaryKind.And, hasA, hasB), w.ColumnAt(nextMap, Entry(w, w.Here, states, w.Int(0))), w.Int(-1));
                var given = w.ColumnAtOrNothing(known, w.Column(from));
                var mapped = w.If(IsRow(w, given), w.ColumnAtOrNothing(map, Entry(w, w.Here, states, given)), w.Int(-1));
                w.Store(nextKnown, w.If(isKnown, w.Column(known), w.If(isMap, mapped, made)));
                var one = w.If(hasA, w.If(hasB, w.Int(-1), w.Column(child)), w.If(hasB, w.Column(sibling), w.Int(-1)));
                w.Store(nextFrom, w.If(isMap, w.If(IsRow(w, FromOf(w)), FromOf(w), w.Column(from)), one));
            });
            Command("Carry", new List<int> { nextKnown, nextFrom, nextMap }, new List<int> { known, from, map }, new List<int>(), new List<int>());
        });
        return (child, known);

        // The row that the map of the row this one is a map from is from. A finished row is from none.
        Leaf FromOf(KernelWriter w)
        {
            var to = w.Column(from);
            var isOpen = w.Op(BinaryKind.And, IsRow(w, to), w.Op(BinaryKind.Less, w.ColumnAtOrNothing(known, to), w.Int(0)));
            return w.If(isOpen, w.ColumnAtOrNothing(from, to), w.Int(-1));
        }

        (Leaf Sibling, Leaf Child) Inputs(KernelWriter w)
        {
            var begin = start(w);
            var (left, below) = (w.Column(sibling), w.Column(child));
            return (w.If(IsRow(w, left), w.ColumnAtOrNothing(known, left), begin), w.If(IsRow(w, below), w.ColumnAtOrNothing(known, below), begin));
        }
    }
}
