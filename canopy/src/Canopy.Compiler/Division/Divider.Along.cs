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
        var climbed = Climb(solved);
        if (along is null)
            foreach (var value in climbed) rows.Variables[value.Key] = value.Value;

        // A state that begins again with each range is never carried from one block of rows to another.
        var states = solved.Parts.OfType<CarriedState>().Where(s => !s.Restarts).ToList();
        var totals = solved.Parts.OfType<CarriedTotal>().ToList();
        var kinds = states.SelectMany(s => layouts.Leaves(s.Before.Type)).Concat(totals.Select(_ => Primitive.I64)).ToList();
        var writes = new List<IReadOnlyList<int>?>();
        var made = new List<string>();
        var inPlace = new HashSet<int>();
        var row = RowOf(solved);
        foreach (var result in solved.Results)
        {
            var count = Count();
            if (result.Output is Emit emit)
            {
                var fact = (FactTable)plan.Contents.Tables.First(t => t.Name == emit.Fact);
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
        Command("Along", kernel, measure, rows.Rows, reads, looked, $"[{string.Join(", ", all.Select(s => $"[{s}]"))}]", totals.Count, $"[{string.Join(", ", made)}]");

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
                    w.Attach(climbed, w.Evaluate(along.Row).Only);
                }

                Write(w, solved.Parts, results, state => restarting.TryGetValue(state, out var own)
                    ? own
                    : [.. carried.Skip(states.TakeWhile(s => s != state).Sum(s => layouts.Leaves(s.Before.Type).Count)).Take(layouts.Leaves(state.Before.Type).Count)],
                    total => carried[kinds.Count - totals.Count + totals.IndexOf(total)], writes, inPlace, row);
            },
            results.Count == 0 ? [] : [.. writes.Select((w, i) => inPlace.Contains(i) ? [] : w)],
            results.Count == 0 ? [] : [.. inPlace.SelectMany(i => writes[i]!)]);
    }

    /// <summary>What the trees and graphs of a solved step give each row.</summary>
    Dictionary<int, Source> Climb(Solved solved)
    {
        var used = VariablesOf([.. solved.Parts.Where(p => p is not Climbed), .. solved.Results]);
        var known = new Dictionary<int, Source>();
        foreach (var part in solved.Parts.OfType<Climbed>())
        {
            if (part.From is Visit visit)
            {
                known.Add(part.Values[0].Id, new(part.Values[0].Type, [Marks(visit, Table(visit.Table, visit.From, visit.Row))]));
                continue;
            }

            var values = General.ValuesOf(part.From);
            var rows = Rows(part.From, [.. values.Where((_, i) => used.Contains(part.Values[i].Id)).Select(v => v.Id)]);
            for (var i = 0; i < values.Count; i++)
                if (rows.Variables.TryGetValue(values[i].Id, out var source))
                    known.Add(part.Values[i].Id, source);
        }

        return known;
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
        IReadOnlyList<IReadOnlyList<int>?> writes, HashSet<int> inPlace, Local? row)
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
                else if (result.Output is Emit emit) w.Make(number, [.. emit.Columns.SelectMany(c => w.Parts(w.Evaluate(c)))], writes[number]!);
                else w.Write(number, ((WriteBytes)result.Output).Pieces);
            });
        }
    }
}
