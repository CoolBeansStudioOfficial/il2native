using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using FoldResult = Canopy.Parallel.FoldResult;

namespace Canopy.Compiler.Division;

/// <summary>The division of the general form for graphics cards: one fold over the rows, for all its rules.</summary>
sealed partial class Divider
{
    /// <summary>Whether every solved step has maps small enough for this device.</summary>
    bool CanFold() => plan.Contents.Stages.SelectMany(s => s.Steps).OfType<Solved>().All(solved =>
        card.ShapeOf(StatesOf(solved, layouts), [.. solved.Parts.OfType<CarriedTotal>().Select(_ => true), .. solved.Results.Where(r => IsCounted(solved, r)).Select(_ => false)]) is not null);

    static int StatesOf(Solved solved, Layouts layouts) =>
        solved.Parts.OfType<CarriedState>().Aggregate(1, (all, s) => Math.Min(all * new States(layouts, s.Before.Type).Count, 1 << 16));

    /// <summary>Whether how many facts a rule gives can be one of the totals. It cannot if that depends on another total.</summary>
    bool IsCounted(Solved solved, Result result) =>
        !StaysInPlace(solved, result) && !result.Condition.Equals(General.True) && !General.DependsOnTotal(solved.Parts, result.Condition);

    /// <summary>Whether what a result says of each row stays at that row. Then nothing has to be put next to each other.</summary>
    bool StaysInPlace(Solved solved, Result result) =>
        result.Output is Emit emit && (FactTable)plan.Contents.Tables.First(t => t.Name == emit.Fact) is var fact && IsDirect(fact) && uses.IsDecidedByRow(solved, result, fact);

    bool IsForPlaces(Solved solved, Result result, Local? row)
    {
        if (result.Output is not Emit emit || !GoesToPlaces((FactTable)plan.Contents.Tables.First(t => t.Name == emit.Fact)) || (IsOnlyRule(emit.Fact) && emit.Columns[0].Equals(row))) return false;
        var carried = new HashSet<int>(solved.Parts.Where(p => p is CarriedState or CarriedTotal).SelectMany(General.Defined).Select(v => v.Id));
        foreach (var named in solved.Parts.OfType<Named>())
            if (VariablesOf([named.Value]).Overlaps(carried))
                carried.Add(named.Variable.Id);
        return !VariablesOf([result.Condition, result.Output]).Overlaps(carried);
    }

    void Fold(Solved solved)
    {
        var (owner, along) = solved.Rows is Expand expand ? ((Scan)expand.Input, expand) : ((Scan)solved.Rows, null);
        var used = VariablesOf([.. solved.Parts, .. solved.Results]);
        var rows = Rows(owner, With(used, along?.Range));
        var states = solved.Parts.OfType<CarriedState>().ToList();
        var row = RowOf(solved);
        var begins = RowNumber;
        if (along is not null)
        {
            var (start, count) = (Column(), Column());
            Apply(rows, [start, count], w => w.Store([start, count], w.Evaluate(along.Range)));
            if (row is not null && !used.Contains(owner.Row.Id))
            {
                // The ranges cover the table, so its rows are the rows, and only where each range begins has to be known.
                var table = layouts.Tables[((RefType)row.Type).Table].Rows;
                var flags = Column();
                Apply(rows, [flags], w => w.Store(flags, w.Op(BinaryKind.Greater, w.Column(count), w.Int(0))));
                var (kept, index) = Keep(flags, rows.Rows);
                begins = Column();
                Command(CommandKind.Scatter, Take(index, kept, [start])[0], RowNumber, kept, table, begins, -1);
                rows = new(table, new() { [row.Id] = new(row.Type, []) });
            }
            else
            {
                var (expanded, from, inner) = Expand(start, count, rows.Rows);
                rows = Gather(rows, from, expanded, used);
                rows.Variables[along.Row.Id] = new(along.Row.Type, [inner]);
                begins = Column();
                Apply(rows, [begins], w =>
                {
                    var before = w.Op(BinaryKind.Subtract, w.Here, w.Int(1));
                    var isSame = w.Op(BinaryKind.And, IsRow(w, before), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(from, before), w.Column(from)));
                    w.Store(begins, w.If(isSame, w.Int(-1), w.Int(0)));
                });
            }
        }

        // Whoever goes over a table with a tree goes over all of its rows and in order.
        foreach (var value in Climb(solved)) rows.Variables[value.Key] = value.Value;

        // What is given to other rows' places needs a pass of its own, unless it depends on what is carried.
        foreach (var result in solved.Results.Where(r => IsForPlaces(solved, r, row)))
        {
            var emit = (Emit)result.Output;
            var (isThere, places) = ReducedOf((FactTable)plan.Contents.Tables.First(t => t.Name == emit.Fact));
            var changes = ChangedBy(isThere, places);
            Command(CommandKind.Update, AddUpdate(rows, changes, w =>
            {
                foreach (var part in solved.Parts.OfType<Named>()) w.DefineLater(part.Variable.Id, part.Value);
                w.Require(w.Evaluate(result.Condition).Only);
                Reduce(w, isThere, places, w.Evaluate(emit.Columns[0]).Only, [.. emit.Columns.Skip(1).Select(w.Evaluate)]);
            }, isShared: true));
            rules.Add((result.Rule, -1, RowNumber, One));
        }

        solved = solved with { Results = solved.Results.Where(r => !IsForPlaces(solved, r, row)).ToSeq() };
        if (solved.Results.Count == 0) return;

        // Where each result goes: every row has a place, or a total counts the places, or flags are gathered afterwards.
        var made = new List<(int Rows, IReadOnlyList<int> Columns, int Every, int Counted, int Flags, int Scale)>();
        var after = new List<Action>();
        var totals = solved.Parts.OfType<CarriedTotal>().Select(_ => true).ToList();
        foreach (var result in solved.Results)
        {
            var isEvery = result.Condition.Equals(General.True);
            var isCounted = IsCounted(solved, result);
            var counted = isCounted ? totals.Count : -1;
            if (isCounted) totals.Add(false);
            var pieces = result.Output is WriteBytes write ? PiecesOf(write) : null;
            var fact = result.Output is Emit emit ? (FactTable)plan.Contents.Tables.First(t => t.Name == emit.Fact) : null;
            var staysInPlace = StaysInPlace(solved, result);

            // A reference says by itself whether it is there.
            var saysItself = staysInPlace && !isEvery && fact!.HasValue && fact.Columns[fact.Keys].Type is RefType;
            IReadOnlyList<int> columns = fact is null ? [.. Enumerable.Range(0, 4).Select(_ => Column())] : [.. ColumnsFor(fact).Skip(staysInPlace ? 1 : 0).SelectMany(c => c)];
            var (number, flags) = (isEvery ? rows.Rows : Count(), isEvery || isCounted || saysItself ? -1 : Column());
            made.Add((isEvery || isCounted ? number : rows.Rows, columns, isEvery || saysItself ? rows.Rows : -1, counted, flags, pieces?.Count ?? 1));
            after.Add(() =>
            {
                if (staysInPlace)
                {
                    layouts.Tables.Add(fact!.Name, new(fact, never, ColumnsFor(fact)) { Direct = new(isEvery ? Direct.Always : flags, columns, IsWord: false) });
                    rules.Add((result.Rule, -1, RowNumber, One));
                    return;
                }

                if (flags >= 0)
                {
                    int index;
                    (number, index) = Keep(flags, rows.Rows);
                    if (pieces is null) columns = Take(index, number, columns);
                }

                if (fact is null)
                {
                    WritePieces(result.Rule, flags >= 0 ? rows.Rows : number, pieces!, columns);
                    return;
                }

                produced[fact.Name].Add((number, columns));
                if (row is not null && ((Emit)result.Output).Columns[0].Equals(row) && IsOnlyRule(fact.Name) && fact.Combine != Combining.Union) finished.Add(fact.Name);
                else finished.Remove(fact.Name);
                rules.Add((result.Rule, number, RowNumber, One));
            });
        }

        var kinds = states.ConvertAll(s => new States(layouts, s.Before.Type));
        var all = StatesOf(solved, layouts);
        List<int> writes = [.. made.SelectMany(m => m.Columns), .. made.Select(m => m.Flags).Where(f => f >= 0)];
        if (states.Count == 0 && totals.Count == 0)
        {
            // Nothing is carried, so each row is only looked at.
            Apply(rows, writes, w => Along(w, w.Int(0), []), 1, [.. made.SelectMany(m => m.Columns.Select(_ => m.Scale)), .. made.Where(m => m.Flags >= 0).Select(_ => 1)]);
            foreach (var finish in after) finish();
            return;
        }

        var shape = card.ShapeOf(all, totals)!;
        var (reads, looked) = card.AddFold(
            rows.Rows, all, totals, writes, [.. made.Select(m => m.Counted)],
            w => states.Select((s, i) => kinds[i].NumberOf(w, w.Evaluate(s.Start))).Zip(Bases(), (n, b) => w.Op(BinaryKind.Multiply, n, w.Int(b))).Aggregate(w.Int(0), (a, b) => w.Op(BinaryKind.Add, a, b)),
            (w, state) => Along(w, state, null), (w, state, before) => Along(w, state, before));
        Command(CommandKind.Fold, kernels, rows.Rows, reads, looked, shape.GroupRows, shape.MapWords, shape.StartWords,
            made.Select(m => new FoldResult(m.Rows, [.. m.Columns], m.Every >= 0 || m.Flags >= 0 ? -1 : 1 + totals.Take(m.Counted).Sum(isWide => isWide ? 2 : 1), m.Flags, m.Scale)));
        kernels += card.KernelsInFold;
        foreach (var finish in after) finish();

        IEnumerable<int> Bases()
        {
            var by = 1;
            foreach (var kind in kinds)
            {
                yield return by;
                by *= kind.Count;
            }
        }

        // One row: what it does to what is carried and, if the totals before it are known, its results.
        (Leaf, IReadOnlyList<Leaf>) Along(KernelWriter w, Leaf state, IReadOnlyList<Leaf>? before)
        {
            w.Bind(rows.Variables);
            var bases = Bases().ToList();
            var (nexts, amounts, number) = (new List<Leaf>(), new List<Leaf>(), 0);
            foreach (var part in solved.Parts)
                switch (part)
                {
                    case Named named: w.DefineLater(named.Variable.Id, named.Value); break;
                    case CarriedTotal total:
                        if (before is not null) w.Define(total.Before.Id, new(total.Before.Type, [before[amounts.Count]]));
                        amounts.Add(w.Evaluate(total.Amount).Only);
                        break;
                    case CarriedState carried:
                        var kind = kinds[number];
                        var digit = kinds.Count == 1 ? state : w.Op(BinaryKind.Remainder, w.Op(BinaryKind.Divide, state, w.Int(bases[number])), w.Int(kind.Count));
                        if (carried.Restarts) digit = w.If(IsRow(w, w.Column(begins)), kind.NumberOf(w, w.Evaluate(carried.Start)), digit);
                        w.Define(carried.Before.Id, kind.ValueOf(w, digit));
                        var next = w.Evaluate(carried.Next);
                        w.Define(carried.After.Id, next);
                        nexts.Add(w.Op(BinaryKind.Multiply, kind.NumberOf(w, next), w.Int(bases[number++])));
                        break;
                }

            for (var i = 0; i < made.Count; i++)
            {
                var (result, where) = (solved.Results[i], made[i]);
                var staysInPlace = StaysInPlace(solved, result);
                var condition = where.Counted >= 0 || (before is not null && (where.Flags >= 0 || staysInPlace)) ? w.Evaluate(result.Condition).Only : w.Bool(true);
                if (where.Counted >= 0) amounts.Add(w.If(condition, w.Int(1), w.Int(0)));
                if (before is null) continue;
                if (where.Flags >= 0) w.Store(where.Flags, condition);
                var place = where.Counted >= 0 ? before[where.Counted] : w.Here;
                w.When(where.Counted >= 0 ? condition : w.Bool(true), () =>
                {
                    if (staysInPlace)
                    {
                        IReadOnlyList<Leaf> leaves = [.. ((Emit)result.Output).Columns.Skip(1).SelectMany(c => w.Parts(w.Evaluate(c)))];
                        w.StoreAt(where.Columns, where.Flags >= 0 || condition == w.Bool(true) ? leaves : [w.If(condition, leaves[0], w.Int(-1))], place);
                        return;
                    }

                    if (result.Output is Emit emit)
                    {
                        w.StoreAt(where.Columns, [.. emit.Columns.SelectMany(c => w.Parts(w.Evaluate(c)))], place);
                        return;
                    }

                    // A row without a fact has pieces without a length.
                    var pieces = PiecesOf((WriteBytes)result.Output);
                    for (var j = 0; j < pieces.Count; j++)
                    {
                        var leaves = LeavesOf(w, pieces[j]).ToList();
                        if (where.Flags >= 0) leaves[0] = w.If(condition, leaves[0], w.Int(0));
                        w.StoreAt(where.Columns, leaves, w.Op(BinaryKind.Add, w.Op(BinaryKind.Multiply, place, w.Int(pieces.Count)), w.Int(j)));
                    }
                });
            }

            return (nexts.Aggregate(w.Int(0), (a, b) => w.Op(BinaryKind.Add, a, b)), amounts);
        }
    }
}
