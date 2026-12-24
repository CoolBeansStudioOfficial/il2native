using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;
using AlongResult = Canopy.Parallel.AlongResult;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Landing = Canopy.Compiler.Rules.Landing;
using AlongPhase = Canopy.Compiler.Rules.AlongPhase;

namespace Canopy.Compiler.Division;

/// <summary>The CPU back end's division of the general form: one kernel that goes over the rows once, for all its rules.</summary>
sealed partial class Divider
{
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
    /// <param name="steps">What is done for a row, in this order.</param>
    /// <param name="arePlain">Whether all of that is quick, and only with what the row itself has.</param>
    /// <param name="puts">Where each result goes, and its columns.</param>
    /// <param name="given">What trees gave the rows.</param>
    /// <param name="changes">The columns of places that results go to.</param>
    KernelReads AddAlong(Solved solved, IEnumerable<(AlongPhase Phase, object Node)> steps, bool arePlain, IReadOnlyList<(Landing Goes, IReadOnlyList<int> Columns)> puts, IReadOnlyDictionary<int, Source> given, IReadOnlyList<int> changes, bool isMeasure)
    {
        var (owner, along) = solved.Rows is Expand expand ? ((Scan)expand.Input, expand) : ((Scan)solved.Rows, null);
        var variables = new Dictionary<int, Source> { [owner.Row.Id] = new(owner.Row.Type, []) };

        // Where rows are gone over range by range, what trees gave them is looked up by row.
        if (along is null)
            foreach (var value in given) variables[value.Key] = value.Value;
        var states = solved.Parts.OfType<CarriedState>().Where(s => !s.Restarts).ToList();
        var totals = solved.Parts.OfType<CarriedTotal>().ToList();
        var kinds = states.SelectMany(s => layouts.Leaves(s.Before.Type)).Concat(totals.Select(_ => Primitive.I64)).ToList();
        List<(AlongPhase Phase, object Node)> order = [.. steps.Where(s => !isMeasure || s.Node is not Result)];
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

                Write(w, solved, order, state => restarting.TryGetValue(state, out var own)
                    ? own
                    : [.. carried.Skip(states.TakeWhile(s => s != state).Sum(s => layouts.Leaves(s.Before.Type).Count)).Take(layouts.Leaves(state.Before.Type).Count)],
                    total => carried[kinds.Count - totals.Count + totals.IndexOf(total)], writes, inPlace, toPlaces, once, RowOf(solved), arePlain);
            },
            isMeasure ? [] : [.. writes.Select((w, i) => inPlace.Contains(i) ? [] : w)],
            isMeasure ? [] : [.. inPlace.SelectMany(i => writes[i]!), .. changes], arePlain);
    }

    Local? RowOf(Solved solved) => uses.RowOf(solved);

    bool IsOnlyRule(string fact) => uses.IsOnlyRule(fact);

    static void Write(
        KernelWriter w, Solved solved, IReadOnlyList<(AlongPhase Phase, object Node)> order, Func<CarriedState, IReadOnlyList<Leaf>> stateOf, Func<CarriedTotal, Leaf> totalOf,
        IReadOnlyList<IReadOnlyList<int>?> writes, HashSet<int> inPlace, IReadOnlyDictionary<int, (int IsThere, IReadOnlyList<Reduced> Values)> toPlaces, HashSet<int> once, Local? row, bool arePlain)
    {
        foreach (var named in solved.Parts.OfType<Named>()) w.DefineLater(named.Variable.Id, named.Value);

        // What is carried to a row is what it was before the row changed anything. So the changes may come in any order.
        foreach (var part in solved.Parts)
            if (part is CarriedTotal total) w.Define(total.Before.Id, new(total.Before.Type, [w.Keep(totalOf(total))]));
            else if (part is CarriedState state) w.Define(state.Before.Id, new(state.Before.Type, [.. stateOf(state).Select(w.Keep)]));
        var numbers = solved.Results.Index().ToDictionary(r => (object)r.Item, r => r.Index, ReferenceEqualityComparer.Instance);
        From(0);

        void From(int step)
        {
            for (var i = step; i < order.Count; i++)
            {
                var (phase, node) = order[i];
                if (phase == AlongPhase.Ask)
                {
                    // Without anything that depends on them, conditions are not worth asking.
                    var next = i + 1;
                    if (order.Skip(next).Any(s => s.Phase == AlongPhase.IfAsked)) w.When(w.Evaluate((Expr)node).Only, () => From(next));
                    return;
                }

                if (phase == AlongPhase.Keep) w.Define(((CarriedState)node).After.Id, w.Evaluate(((CarriedState)node).Before));
                else if (node is CarriedTotal total)
                {
                    var sum = totalOf(total);
                    w.Assign(sum, w.Op(BinaryKind.Add, sum, w.Evaluate(total.Amount).Only));
                }
                else if (node is CarriedState state)
                {
                    var (held, next) = (stateOf(state), w.Evaluate(state.Next).Leaves.Select(w.Keep).ToList());
                    w.Define(state.After.Id, new(state.After.Type, next));
                    for (var leaf = 0; leaf < next.Count; leaf++) w.Assign(held[leaf], next[leaf]);
                }
                else Give((Result)node, numbers[node]);
            }
        }

        void Give(Result result, int number)
        {
            if (arePlain)
            {
                w.MakeIf(w.Evaluate(result.Condition).Only, number, [.. ((Emit)result.Output).Columns.SelectMany(c => w.Parts(w.Evaluate(c)))], writes[number]!);
                return;
            }

            w.When(w.Evaluate(result.Condition).Only, () =>
            {
                if (inPlace.Contains(number)) w.StoreAt(writes[number]!, [.. ((Emit)result.Output).Columns.SelectMany(c => w.Parts(w.Evaluate(c)))], w.Evaluate(row!).Only);
                else if (toPlaces.TryGetValue(number, out var places)) Reduce(w, places.IsThere, places.Values, w.Evaluate(((Emit)result.Output).Columns[0]).Only, [.. ((Emit)result.Output).Columns.Skip(1).Select(w.Evaluate)], once.Contains(number));
                else if (result.Output is Emit emit) w.Make(number, [.. emit.Columns.SelectMany(c => w.Parts(w.Evaluate(c)))], writes[number]!);
                else w.Write(number, ((WriteBytes)result.Output).Pieces);
            });
        }
    }
}
