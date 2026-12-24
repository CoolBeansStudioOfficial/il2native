using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;
using AlongResult = Canopy.Parallel.AlongResult;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Landing = Canopy.Compiler.Rules.Landing;

namespace Canopy.Compiler.Division;

/// <summary>The CPU back end's division of the general form: one kernel that goes over the rows once, for all its rules.</summary>
sealed partial class Divider
{
    void Run(Solved solved)
    {
        var owner = (Scan)(solved.Rows is Expand expand ? expand.Input : solved.Rows);
        var given = Climb(solved);
        var row = RowOf(solved);
        var (puts, made) = (new List<(Landing Goes, IReadOnlyList<int> Columns)>(), new List<AlongResult>());
        foreach (var result in solved.Results)
        {
            var count = Count();
            if (result.Output is not Emit emit)
            {
                puts.Add((Landing.Bytes, []));
                made.Add(new(count, [], Column('b'), -1));
                continue;
            }

            var fact = Fact(emit.Fact);
            var isOnce = IsOnlyRule(emit.Fact) && emit.Columns[0].Equals(row);
            if (IsDirect(fact) || (GoesToPlaces(fact) && !isOnce))
            {
                puts.Add((isOnce ? Landing.OwnPlace : Landing.Place, []));
                made.Add(new(count, [], -1, One));
                continue;
            }

            int[] columns = [.. ColumnsFor(fact).SelectMany(c => c)];
            var isEvery = row is not null && result.Condition.Equals(General.True) && emit.Columns[0].Equals(row);
            puts.Add((isEvery ? Landing.Every : Landing.Next, columns));
            made.Add(new(count, columns, -1, isEvery ? layouts.Tables[((RefType)row!.Type).Table].Rows : -1));
        }

        List<int> changes = [.. solved.Results.Zip(puts).Where(r => r.Second.Goes is Landing.Place or Landing.OwnPlace).SelectMany(r => ReducedOf(Fact(((Emit)r.First.Output).Fact)) is var (isThere, places) ? ChangedBy(isThere, places) : [])];
        var (reads, looked) = AddAlong(solved, puts, given, changes, isMeasure: false);
        var (kernel, measure) = (kernels++, -1);
        if (solved.Parts.Any(p => p is CarriedTotal or CarriedState { Restarts: false }))
        {
            var (more, others) = AddAlong(solved, puts, given, changes, isMeasure: true);
            (reads, looked, measure) = (reads.With(more), looked.With(others), kernels++);
        }

        Command(CommandKind.Along, kernel, measure, layouts.Tables[owner.Table].Rows, reads, looked, ValuesOf(solved), solved.Parts.OfType<CarriedTotal>().Count(), made, changes);
        for (var i = 0; i < puts.Count; i++)
            Keep(solved.Results[i], puts[i].Goes, made[i].Rows, puts[i].Goes == Landing.Bytes ? made[i].Bytes : RowNumber, puts[i].Columns, row is not null && solved.Results[i].Output is Emit emit && emit.Columns[0].Equals(row) && IsOnlyRule(emit.Fact) && Fact(emit.Fact).Combine != Combining.Union);
    }

    /// <summary>Remembers where a result of the general form is.</summary>
    /// <param name="isFinal">Whether its facts are in their order, and nothing else makes any.</param>
    void Keep(Result result, Landing goes, int count, int bytes, IReadOnlyList<int> columns, bool isFinal)
    {
        rules.Add((result.Rule, goes is Landing.Place or Landing.OwnPlace ? -1 : count, bytes, One));
        if (goes is Landing.Bytes or Landing.Place or Landing.OwnPlace) return;
        var fact = ((Emit)result.Output).Fact;
        produced[fact].Add((count, columns));
        if (isFinal) finished.Add(fact);
        else finished.Remove(fact);
    }

    /// <summary>Every value that the states can have that are carried from one block of rows to another. One that begins again with each range never is.</summary>
    IReadOnlyList<IReadOnlyList<string>> ValuesOf(Solved solved) =>
        solved.Parts.OfType<CarriedState>().Where(s => !s.Restarts).Aggregate((List<IReadOnlyList<string>>)[[]], (before, state) =>
        {
            var values = new States(layouts, state.Before.Type).Values;
            return [.. before.SelectMany(b => values.Select(v => (IReadOnlyList<string>)[.. b, .. v]))];
        });

    /// <summary>Adds the kernel that goes along the rows, or the one that only finds what is carried on.</summary>
    /// <param name="puts">Where each result goes, and its columns.</param>
    /// <param name="given">What trees gave the rows.</param>
    /// <param name="changes">The columns of places that results go to.</param>
    KernelReads AddAlong(Solved solved, IReadOnlyList<(Landing Goes, IReadOnlyList<int> Columns)> puts, IReadOnlyDictionary<int, Source> given, IReadOnlyList<int> changes, bool isMeasure)
    {
        var (owner, along) = solved.Rows is Expand expand ? ((Scan)expand.Input, expand) : ((Scan)solved.Rows, null);
        var variables = new Dictionary<int, Source> { [owner.Row.Id] = new(owner.Row.Type, []) };

        // Where rows are gone over range by range, what trees gave them is looked up by row.
        if (along is null)
            foreach (var value in given) variables[value.Key] = value.Value;
        var states = solved.Parts.OfType<CarriedState>().Where(s => !s.Restarts).ToList();
        var totals = solved.Parts.OfType<CarriedTotal>().ToList();
        var kinds = states.SelectMany(s => layouts.Leaves(s.Before.Type)).Concat(totals.Select(_ => Primitive.I64)).ToList();
        IReadOnlyList<Result> results = isMeasure ? [] : solved.Results;
        List<IReadOnlyList<int>?> writes = [.. puts.Select(p => p.Goes == Landing.Bytes ? null : p.Columns)];
        HashSet<int> Those(Landing goes) => [.. puts.Index().Where(p => p.Item.Goes == goes).Select(p => p.Index)];
        var (inPlace, once) = (Those(Landing.Every), Those(Landing.OwnPlace));
        var toPlaces = Those(Landing.Place).Concat(once).ToDictionary(i => i, i => ReducedOf(Fact(((Emit)solved.Results[i].Output).Fact)));
        return cpu.AddAlong(
            kinds,
            w => [.. states.SelectMany(s => w.Evaluate(s.Start).Leaves).Select(w.Keep)],
            (w, carried) =>
            {
                w.Bind(variables);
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
                    total => carried[kinds.Count - totals.Count + totals.IndexOf(total)], writes, inPlace, toPlaces, once, RowOf(solved));
            },
            isMeasure ? [] : [.. writes.Select((w, i) => inPlace.Contains(i) ? [] : w)],
            isMeasure ? [] : [.. inPlace.SelectMany(i => writes[i]!), .. changes]);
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

    Local? RowOf(Solved solved) => uses.RowOf(solved);

    bool IsOnlyRule(string fact) => uses.IsOnlyRule(fact);

    static void Write(
        KernelWriter w, IReadOnlyList<Part> parts, IReadOnlyList<Result> results, Func<CarriedState, IReadOnlyList<Leaf>> stateOf, Func<CarriedTotal, Leaf> totalOf,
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
            foreach (var part in parts)
            {
                if (part is Named or Climbed || IsInside(part) != isInside) continue;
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
