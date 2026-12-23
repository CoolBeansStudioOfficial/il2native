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
        var (inPlace, once) = (new HashSet<int>(), new HashSet<int>());
        var toPlaces = new Dictionary<int, (int IsThere, IReadOnlyList<Reduced> Values)>();
        var row = RowOf(solved);
        foreach (var result in solved.Results)
        {
            var count = Count();
            if (result.Output is Emit emit)
            {
                var fact = (FactTable)plan.Contents.Tables.First(t => t.Name == emit.Fact);
                var isOnce = IsOnlyRule(emit.Fact) && emit.Columns[0].Equals(row);
                if (IsDirect(fact) || (GoesToPlaces(fact) && !isOnce))
                {
                    if (isOnce) once.Add(writes.Count);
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
                    total => carried[kinds.Count - totals.Count + totals.IndexOf(total)], writes, inPlace, toPlaces, once, row);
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
        IReadOnlyList<IReadOnlyList<int>?> writes, HashSet<int> inPlace, IReadOnlyDictionary<int, (int IsThere, IReadOnlyList<Reduced> Values)> toPlaces, HashSet<int> once, Local? row)
    {
        var guard = Guard.Of(parts, results);
        bool IsInside(object item) => guard?.Inside.Contains(item) == true;
        var outside = Needed(parts.Cast<object>().Concat(results).Where(i => i is not (Named or Climbed) && !IsInside(i)));
        foreach (var named in parts.OfType<Named>()) w.DefineLater(named.Variable.Id, named.Value);

        // What is carried to a row is what it was before the row changed anything. So the changes may come in any order.
        foreach (var part in parts)
            if (part is CarriedTotal total) w.Define(total.Before.Id, new(total.Before.Type, [w.Keep(totalOf(total))]));
            else if (part is CarriedState state) w.Define(state.Before.Id, new(state.Before.Type, [.. stateOf(state).Select(w.Keep)]));
        foreach (var state in parts.OfType<CarriedState>().Where(s => IsInside(s) && outside.Contains(s.After.Id))) w.Define(state.After.Id, w.Evaluate(state.Before));
        Do(isInside: false);
        if (guard is not null) Ask(0);

        // One after another, so that most rows need only the first.
        void Ask(int number)
        {
            if (number == guard!.Conditions.Count) Do(isInside: true);
            else w.When(w.Evaluate(guard.Conditions[number]).Only, () => Ask(number + 1));
        }

        void Do(bool isInside)
        {
            // What several parts need is computed for all of them, if one certainly does. Otherwise it is computed where it is needed.
            var items = parts.Cast<object>().Concat(results).Where(i => i is not (Named or Climbed) && IsInside(i) == isInside).ToList();
            var (needed, certain) = (Needed(items), Certain(items));
            var uses = items.Concat(parts.OfType<Named>().Where(n => needed.Contains(n.Variable.Id)))
                .SelectMany(p => Nodes.All(p).OfType<Local>().Select(l => l.Id).Distinct()).GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
            bool IsShared(int variable) => uses.TryGetValue(variable, out var count) && count > 2;
            w.Remember(parts.OfType<Named>().Select(n => n.Variable.Id).Where(v => IsShared(v) && !certain.Contains(v)));
            foreach (var part in parts)
            {
                if (part is Named named)
                {
                    // It also counts where it is defined.
                    if (IsShared(named.Variable.Id) && certain.Contains(named.Variable.Id)) w.Evaluate(named.Variable);
                    continue;
                }

                if (part is Climbed || IsInside(part) != isInside) continue;
                if (part is CarriedTotal total)
                {
                    var sum = totalOf(total);
                    w.Assign(sum, w.Op(BinaryKind.Add, sum, w.Evaluate(total.Amount).Only));
                    continue;
                }

                var state = (CarriedState)part;
                var (held, next) = (stateOf(state), w.Evaluate(state.Next).Leaves.Select(w.Keep).ToList());
                w.Define(state.After.Id, new(state.After.Type, next));
                for (var i = 0; i < next.Count; i++) w.Assign(held[i], next[i]);
            }

            for (var i = 0; i < results.Count; i++)
            {
                var (result, number) = (results[i], i);
                if (IsInside(result) != isInside) continue;
                w.When(w.Evaluate(result.Condition).Only, () =>
                {
                    if (inPlace.Contains(number)) w.StoreAt(writes[number]!, [.. ((Emit)result.Output).Columns.SelectMany(c => w.Parts(w.Evaluate(c)))], w.Evaluate(row!).Only);
                    else if (toPlaces.TryGetValue(number, out var places)) Reduce(w, places.IsThere, places.Values, w.Evaluate(((Emit)result.Output).Columns[0]).Only, [.. ((Emit)result.Output).Columns.Skip(1).Select(w.Evaluate)], once.Contains(number));
                    else if (result.Output is Emit emit) w.Make(number, [.. emit.Columns.SelectMany(c => w.Parts(w.Evaluate(c)))], writes[number]!);
                    else w.Write(number, ((WriteBytes)result.Output).Pieces);
                });
            }
        }

        // The variables that some parts and results need for every row, whatever is chosen there.
        HashSet<int> Certain(IEnumerable<object> items)
        {
            var certain = new HashSet<int>();
            var definitions = parts.OfType<Named>().ToDictionary(n => n.Variable.Id, n => n.Value);
            var waiting = new Stack<object>(items.Select(i => i switch { Result result => result.Condition, CarriedTotal total => total.Amount, CarriedState state => (object)state.Next, _ => i }));
            while (waiting.Count > 0)
            {
                var node = waiting.Pop();
                if (node is Local local && certain.Add(local.Id) && definitions.TryGetValue(local.Id, out var value)) waiting.Push(value);
                foreach (var part in node is Choose choose ? [choose.Condition] : Nodes.Children(node)) waiting.Push(part);
            }

            return certain;
        }

        // The variables that some parts and results use, also through others.
        HashSet<int> Needed(IEnumerable<object> items)
        {
            var needed = new HashSet<int>();
            var definitions = parts.OfType<Named>().ToDictionary(n => n.Variable.Id, n => n.Value);
            var waiting = new Stack<object>(items.SelectMany(i => i is Result result ? [result.Condition, result.Output] : new[] { i }));
            while (waiting.Count > 0)
                foreach (var local in Nodes.All(waiting.Pop()).OfType<Local>())
                    if (needed.Add(local.Id) && definitions.TryGetValue(local.Id, out var value)) waiting.Push(value);
            return needed;
        }
    }
}
