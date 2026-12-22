using Canopy.Compiler.Cpu;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;

namespace Canopy.Compiler.Division;

/// <summary>The CPU back end's division of the general form: one kernel that goes over the rows once, for all its rules.</summary>
sealed partial class Divider
{
    void Run(Solved solved)
    {
        var (owner, along) = solved.Rows is Expand expand ? ((Scan)expand.Input, expand) : ((Scan)solved.Rows, null);
        var rows = Rows(owner, VariablesOf([solved.Rows, .. solved.Parts, .. solved.Results]));

        // Where rows are gone over range by range, what trees gave them is looked up by row.
        var given = Climb(solved);
        if (along is null)
            foreach (var value in given) rows.Variables[value.Key] = value.Value;

        // A state that begins again with each range is never carried from one block of rows to another.
        var states = solved.Parts.OfType<CarriedState>().Where(s => !s.Restarts).ToList();
        var totals = solved.Parts.OfType<CarriedTotal>().ToList();
        var kinds = states.SelectMany(s => layouts.Leaves(s.Before.Type)).Concat(totals.Select(_ => Primitive.I64)).ToList();
        var writes = new List<IReadOnlyList<int>?>();
        var made = new List<string>();
        var inPlace = new HashSet<int>();
        var toPlaces = new Dictionary<int, (int IsThere, IReadOnlyList<Reduced> Values)>();
        var row = RowOf(solved);
        foreach (var result in solved.Results)
        {
            var count = Count();
            if (result.Output is Emit emit)
            {
                var fact = (FactTable)plan.Contents.Tables.First(t => t.Name == emit.Fact);
                if (GoesToPlaces(fact) && !(IsOnlyRule(emit.Fact) && emit.Columns[0].Equals(row)))
                {
                    toPlaces.Add(writes.Count, ReducedOf(fact));
                    writes.Add([]);
                    made.Add($"new({count}, [], -1, {One})");
                    rules.Add((result.Rule, -1, RowNumber, One));
                    continue;
                }

                List<int> columns = [.. ColumnsFor(fact).SelectMany(c => c)];
                writes.Add(columns);
                var isEvery = row is not null && result.Condition.Equals(General.True) && emit.Columns[0].Equals(row);
                if (isEvery) inPlace.Add(writes.Count - 1);
                made.Add($"new({count}, {Text(columns)}, -1, {(isEvery ? layouts.Tables[((RefType)row!.Type).Table].Rows : -1)})");
                produced[emit.Fact].Add((count, columns));
                if (row is not null && emit.Columns[0].Equals(row) && IsOnlyRule(emit.Fact) && fact.Combine != Combining.Union) finished.Add(emit.Fact);
                else finished.Remove(emit.Fact);
                rules.Add((result.Rule, count, RowNumber, One));
                continue;
            }

            var output = Column('b');
            writes.Add(null);
            made.Add($"new({count}, [], {output}, -1)");
            rules.Add((result.Rule, count, output, One));
        }

        List<int> changes = [.. toPlaces.Values.SelectMany(p => ChangedBy(p.IsThere, p.Values))];
        var (reads, looked) = Add(solved.Results);
        var (kernel, measure) = (kernels++, -1);
        if (kinds.Count > 0)
        {
            var (more, others) = Add([]);
            (reads, looked, measure) = ([.. reads.Concat(more).Distinct()], [.. looked.Concat(others).Distinct()], kernels++);
        }

        var all = states.Aggregate(new List<string> { "" }, (before, state) =>
        {
            var values = new States(layouts, state.Before.Type).Values;
            return [.. before.SelectMany(b => values.Select(v => b + (b == "" ? "" : ", ") + string.Join(", ", v)))];
        });
        Command("Along", kernel, measure, rows.Rows, reads, looked, $"[{string.Join(", ", all.Select(s => $"[{s}]"))}]", totals.Count, $"[{string.Join(", ", made)}]", changes);

        (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) Add(IReadOnlyList<Result> results) => cpu.AddAlong(
            kinds,
            w => [.. states.SelectMany(s => w.Evaluate(s.Start).Leaves).Select(w.Keep)],
            (w, carried) =>
            {
                w.Bind(rows.Variables);
                var restarting = new Dictionary<CarriedState, IReadOnlyList<Leaf>>();
                if (along is not null)
                {
                    var range = w.Evaluate(along.Range);
                    foreach (var state in solved.Parts.OfType<CarriedState>().Where(s => s.Restarts))
                        restarting.Add(state, [.. w.Evaluate(state.Start).Leaves.Select(w.Declare)]);
                    w.Define(along.Row.Id, new(along.Row.Type, [w.Over(range.Leaves[0], range.Leaves[1])]));
                    w.Attach(given, w.Evaluate(along.Row).Only);
                }

                Write(w, solved.Parts, results, state => restarting.TryGetValue(state, out var own)
                    ? own
                    : [.. carried.Skip(states.TakeWhile(s => s != state).Sum(s => layouts.Leaves(s.Before.Type).Count)).Take(layouts.Leaves(state.Before.Type).Count)],
                    total => carried[kinds.Count - totals.Count + totals.IndexOf(total)], writes, inPlace, toPlaces, row);
            },
            results.Count == 0 ? [] : [.. writes.Select((w, i) => inPlace.Contains(i) ? [] : w)],
            results.Count == 0 ? [] : [.. inPlace.SelectMany(i => writes[i]!), .. changes]);
    }

    /// <summary>What each tree or graph gave the rows of its table. Several steps may use one.</summary>
    readonly Dictionary<Relation, IReadOnlyDictionary<int, Source>> climbed = [];

    /// <summary>What the trees and graphs of a solved step give each row.</summary>
    Dictionary<int, Source> Climb(Solved solved)
    {
        var known = new Dictionary<int, Source>();
        foreach (var part in solved.Parts.OfType<Climbed>())
        {
            var isVisit = part.From is Visit;
            var values = General.ValuesOf(part.From);
            if (!climbed.TryGetValue(part.From, out var given)) climbed.Add(part.From, given = isVisit ? Visited((Visit)part.From) : Rows(part.From, NeededOf(part.From)).Variables);
            for (var i = 0; i < part.Values.Count; i++)
                if (given.TryGetValue(isVisit ? 0 : values[i].Id, out var source))
                    known.Add(part.Values[i].Id, source);
        }

        return known;

        Dictionary<int, Source> Visited(Visit visit) => new() { [0] = new(new PrimitiveType(Primitive.Bool), [Marks(visit, Table(visit.Table, visit.From, visit.Row))]) };

        // What any step needs of it.
        HashSet<int> NeededOf(Relation from)
        {
            var values = General.ValuesOf(from);
            var needed = new HashSet<int>();
            foreach (var step in plan.Contents.Stages.SelectMany(s => s.Steps).OfType<Solved>())
            {
                var used = VariablesOf([.. step.Parts.Where(p => p is not Climbed), .. step.Results]);
                foreach (var part in step.Parts.OfType<Climbed>().Where(p => p.From.Equals(from)))
                    needed.UnionWith(values.Where((_, i) => used.Contains(part.Values[i].Id)).Select(v => v.Id));
            }

            return needed;
        }
    }

    /// <summary>The variable that goes through each row of a table once and in order, if there is one.</summary>
    Local? RowOf(Solved solved) => solved.Rows switch
    {
        Scan scan => scan.Row,
        Expand { Input: Scan owner, Range: ColumnOf { Type: RangeType { Table: var table } } column } expand
            when plan.Assumes.Contains(new(owner.Table, column.Name, table)) => expand.Row,
        _ => null,
    };

    bool IsOnlyRule(string fact) =>
        plan.Contents.Stages.SelectMany(s => s.Steps).SelectMany(Reading.Model.RulesOf).Count(r => r.Output is Emit e && e.Fact == fact) == 1;

    static void Write(
        CSharpKernels.CSharpWriter w, IReadOnlyList<Part> parts, IReadOnlyList<Result> results, Func<CarriedState, IReadOnlyList<Leaf>> stateOf, Func<CarriedTotal, Leaf> totalOf,
        IReadOnlyList<IReadOnlyList<int>?> writes, HashSet<int> inPlace, IReadOnlyDictionary<int, (int IsThere, IReadOnlyList<Reduced> Values)> toPlaces, Local? row)
    {
        // What several parts need is computed for all of them. What one needs is computed where it does.
        var uses = parts.Cast<object>().Concat(results.SelectMany(r => new object[] { r.Condition, r.Output }))
            .SelectMany(p => Nodes.All(p).OfType<Local>().Select(l => l.Id).Distinct()).GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
        foreach (var part in parts)
            switch (part)
            {
                case Named named:
                    w.DefineLater(named.Variable.Id, named.Value);

                    // It also counts where it is defined.
                    if (uses[named.Variable.Id] > 2) w.Evaluate(named.Variable);
                    break;

                case Climbed: break;

                case CarriedTotal total:
                    var sum = totalOf(total);
                    w.Define(total.Before.Id, new(total.Before.Type, [w.Keep(sum)]));
                    w.Assign(sum, w.Op(BinaryKind.Add, sum, w.Evaluate(total.Amount).Only));
                    break;

                case CarriedState state:
                    var held = stateOf(state);
                    w.Define(state.Before.Id, new(state.Before.Type, [.. held.Select(w.Keep)]));
                    var next = w.Evaluate(state.Next).Leaves.Select(w.Keep).ToList();
                    w.Define(state.After.Id, new(state.After.Type, next));
                    for (var i = 0; i < next.Count; i++) w.Assign(held[i], next[i]);
                    break;
            }

        for (var i = 0; i < results.Count; i++)
        {
            var (result, number) = (results[i], i);
            w.When(w.Evaluate(result.Condition).Only, () =>
            {
                if (inPlace.Contains(number)) w.StoreAt(writes[number]!, [.. ((Emit)result.Output).Columns.SelectMany(c => w.Parts(w.Evaluate(c)))], w.Evaluate(row!).Only);
                else if (toPlaces.TryGetValue(number, out var places)) Reduce(w, places.IsThere, places.Values, w.Evaluate(((Emit)result.Output).Columns[0]).Only, [.. ((Emit)result.Output).Columns.Skip(1).Select(w.Evaluate)]);
                else if (result.Output is Emit emit) w.Make(number, [.. emit.Columns.SelectMany(c => w.Parts(w.Evaluate(c)))], writes[number]!);
                else w.Write(number, ((WriteBytes)result.Output).Pieces);
            });
        }
    }
}
