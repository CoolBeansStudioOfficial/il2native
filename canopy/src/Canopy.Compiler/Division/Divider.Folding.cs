using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Emit = Canopy.Compiler.Plan.Emit;
using Expand = Canopy.Compiler.Plan.Expand;
using Fold = Canopy.Compiler.Rules.Fold;
using Result = Canopy.Compiler.Plan.Result;

namespace Canopy.Compiler.Division;

/// <summary>What the kernels of the general form do on graphics cards, by the numbers that <see cref="FoldDividing"/> gives them.</summary>
sealed partial class Divider
{
    /// <summary>Whether every solved step has maps small enough for this device.</summary>
    bool CanFold() => plan.Contents.Stages.SelectMany(s => s.Steps).OfType<Solved>().All(solved =>
        card.ShapeOf(StatesOf(solved, layouts), [.. solved.Parts.OfType<CarriedTotal>().Select(_ => true), .. solved.Results.Where(r => IsCounted(solved, r)).Select(_ => false)]) is not null);

    /// <summary>How many values all that is carried can have together.</summary>
    public static int StatesOf(Solved solved, Layouts layouts) =>
        solved.Parts.OfType<CarriedState>().Aggregate(1, (all, s) => Math.Min(all * new States(layouts, s.Before.Type).Count, 1 << 16));

    /// <summary>Whether how many facts a rule gives can be one of the totals. It cannot if that depends on another total.</summary>
    bool IsCounted(Solved solved, Result result) =>
        !(result.Output is Emit emit && Fact(emit.Fact) is var fact && IsDirect(fact) && uses.IsDecidedByRow(solved, result, fact))
        && !result.Condition.Equals(Solving.General.True) && !Solving.General.DependsOnTotal(solved.Parts, result.Condition);

    /// <summary>Adds the commands of a fold, and remembers where its results are.</summary>
    void Take(PlanDivision.Step step, Solved solved, PlanDivision.Folded folded)
    {
        Take(step);
        var n = folded.Solution;
        int Of(Label name) => NumberOf(step.Partition, name);
        var rows = step.Arguments[new(step.Commands[0].At.Step, Times.Of(n, Fold.All), 0)].Where(a => a.Value.Is == Giving.Count).Select(a => Of(a.Value.Label)).FirstOrDefault();
        foreach (var result in folded.Results.OrderBy(r => r.Goes != Landing.Place))
        {
            var (made, i, hasFlags) = (solved.Results[result.Number], result.Number, result.HasFlags);
            if (result.Goes == Landing.Bytes)
            {
                rules.Add((made.Rule, Of(Fold.Size(n, i)), Of(Fold.Bytes(n, i)), One));
                continue;
            }

            var fact = Fact(((Emit)made.Output).Fact);
            IReadOnlyList<int> Columns(Func<int, Label> of, int skip = 0) => [.. ColumnsOf(fact, part => part).Where(part => part > skip * 64).Select(part => Of(of(part)))];
            if (result.Goes == Landing.OwnPlace)
                layouts.Tables.Add(fact.Name, new(fact, never, ColumnsFor(fact))
                {
                    Direct = new(result.IsEvery ? Direct.Always : hasFlags ? Of(Fold.Flags(n, folded.HasMaps, i)) : -1, Columns(part => Fold.Column(n, folded.HasMaps, i, part), skip: 1), IsWord: false),
                });
            Keep(
                made, result.Goes, result.Goes != Landing.Next ? -1 : hasFlags ? Of(Fold.Kept(n, i)) : result.IsCounted ? Of(Fold.Counted(n, i)) : rows, RowNumber,
                result.Goes != Landing.Next ? [] : Columns(part => hasFlags ? Fold.Taken(n, i, part) : Fold.Column(n, folded.HasMaps, i, part)), result.IsFinal);
        }
    }

    /// <summary>Adds the kernel of a command, or the kernels of the fold.</summary>
    KernelReads AddFold(int partition, PlanDivision.Folded folded, Solved solved, int number, int rows, IReadOnlyList<int> writes, IReadOnlyList<int> changes)
    {
        var along = solved.Rows as Expand;
        var owner = (Scan)(along?.Input ?? solved.Rows);
        int Of(Label name) => NumberOf(partition, name);
        var n = folded.Solution;
        switch (number)
        {
            case Fold.Ranges:
                return card.Add(w =>
                {
                    w.Bind(new Dictionary<int, Source> { [owner.Row.Id] = new(owner.Row.Type, []) });
                    w.Store(writes, w.Evaluate(along!.Range));
                }, writes, rows);
            case Fold.HasRows: return card.Add(w => w.Store(writes[0], w.Op(BinaryKind.Greater, w.Column(Of(Fold.Start(n, 2))), w.Int(0))), writes, rows);
            case Fold.BeginsHere:
                return card.Add(w =>
                {
                    var (from, before) = (Of(Fold.OwnerOf(n)), w.Op(BinaryKind.Subtract, w.Here, w.Int(1)));
                    var isSame = w.Op(BinaryKind.And, IsRow(w, before), w.Op(BinaryKind.Equal, w.ColumnAtOrNothing(from, before), w.Column(from)));
                    w.Store(writes[0], w.If(isSame, w.Int(-1), w.Int(0)));
                }, writes, rows);
        }

        var variables = HeldFor(partition, n);
        if (number < Fold.All)
        {
            var result = solved.Results[number - Fold.Update];
            var emit = (Emit)result.Output;
            var (isThere, places) = ReducedOf(Fact(emit.Fact));
            return card.AddStage(w =>
            {
                w.Bind(variables);
                foreach (var part in solved.Parts.OfType<Named>()) w.DefineLater(part.Variable.Id, part.Value);
                w.Require(w.Evaluate(result.Condition).Only);
                Reduce(w, isThere, places, w.Evaluate(emit.Columns[0]).Only, [.. emit.Columns.Skip(1).Select(w.Evaluate)]);
            }, [], rows, changes, isShared: true);
        }

        var states = solved.Parts.OfType<CarriedState>().ToList();
        var kinds = states.ConvertAll(s => new States(layouts, s.Before.Type));

        // Nothing may be carried. Then each row is only looked at.
        if (!folded.HasMaps) return card.Add(w => Along(w, w.Int(0), []), writes, rows);
        var stored = folded.Results.Where(r => r.Goes != Landing.Place).ToList();
        List<bool> totals = [.. solved.Parts.OfType<CarriedTotal>().Select(_ => true), .. stored.Where(r => r.IsCounted).Select(_ => false)];
        return card.AddFold(
            rows, StatesOf(solved, layouts), totals, writes, [.. stored.Select(CountedBy)],
            w => states.Select((s, i) => kinds[i].NumberOf(w, w.Evaluate(s.Start))).Zip(Bases(), (n, b) => w.Op(BinaryKind.Multiply, n, w.Int(b))).Aggregate(w.Int(0), (a, b) => w.Op(BinaryKind.Add, a, b)),
            (w, state) => Along(w, state, null), (w, state, before) => Along(w, state, before));

        // Which total counts a result, or -1.
        int CountedBy(FoldedResult result) => result.IsCounted ? solved.Parts.OfType<CarriedTotal>().Count() + folded.Results.Count(r => r.IsCounted && r.Number < result.Number) : -1;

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
            w.Bind(variables);
            var (nexts, amounts, digits) = (new List<Leaf>(), new List<Leaf>(), 0);
            var bases = folded.HasMaps ? Bases().ToList() : [];
            foreach (var part in solved.Parts)
                switch (part)
                {
                    case Named named: w.DefineLater(named.Variable.Id, named.Value); break;
                    case CarriedTotal total:
                        if (before is not null) w.Define(total.Before.Id, new(total.Before.Type, [before[amounts.Count]]));
                        amounts.Add(w.Evaluate(total.Amount).Only);
                        break;
                    case CarriedState carried:
                        var kind = kinds[digits];
                        var digit = kinds.Count == 1 ? state : w.Op(BinaryKind.Remainder, w.Op(BinaryKind.Divide, state, w.Int(bases[digits])), w.Int(kind.Count));
                        if (carried.Restarts) digit = w.If(IsRow(w, w.Column(Of(Fold.BeginsAt(n, named.ContainsKey(Fold.BeginsAt(n, isCovered: true)))))), kind.NumberOf(w, w.Evaluate(carried.Start)), digit);
                        w.Define(carried.Before.Id, kind.ValueOf(w, digit));
                        var next = w.Evaluate(carried.Next);
                        w.Define(carried.After.Id, next);
                        nexts.Add(w.Op(BinaryKind.Multiply, kind.NumberOf(w, next), w.Int(bases[digits++])));
                        break;
                }

            foreach (var where in folded.Results.Where(r => r.Goes != Landing.Place))
            {
                var (result, flags, staysInPlace) = (solved.Results[where.Number], where.HasFlags ? Of(Fold.Flags(n, folded.HasMaps, where.Number)) : -1, where.Goes == Landing.OwnPlace);
                var counted = CountedBy(where);
                var condition = counted >= 0 || (before is not null && (flags >= 0 || staysInPlace)) ? w.Evaluate(result.Condition).Only : w.Bool(true);
                if (counted >= 0) amounts.Add(w.If(condition, w.Int(1), w.Int(0)));
                if (before is null) continue;
                if (flags >= 0) w.Store(flags, condition);
                var place = counted >= 0 ? before[counted] : w.Here;
                IReadOnlyList<int> Columns(IEnumerable<int> parts) => [.. parts.Select(part => Of(Fold.Column(n, folded.HasMaps, where.Number, part)))];
                w.When(counted >= 0 ? condition : w.Bool(true), () =>
                {
                    if (result.Output is Emit emit)
                    {
                        // A row without a fact that stays with it has no reference.
                        var columns = Columns(ColumnsOf(Fact(emit.Fact), part => part).Where(part => !staysInPlace || part > 64));
                        IReadOnlyList<Leaf> leaves = [.. emit.Columns.Skip(staysInPlace ? 1 : 0).SelectMany(c => w.Parts(w.Evaluate(c)))];
                        w.StoreAt(columns, !staysInPlace || flags >= 0 || condition == w.Bool(true) ? leaves : [w.If(condition, leaves[0], w.Int(-1))], place);
                        return;
                    }

                    // A row that writes nothing has pieces without a length.
                    var pieces = PiecesOf(layouts, (WriteBytes)result.Output);
                    for (var j = 0; j < pieces.Count; j++)
                    {
                        var leaves = LeavesOf(w, pieces[j]).ToList();
                        if (flags >= 0) leaves[0] = w.If(condition, leaves[0], w.Int(0));
                        w.StoreAt(Columns([1, 2, 3, 4]), leaves, w.Op(BinaryKind.Add, w.Op(BinaryKind.Multiply, place, w.Int(pieces.Count)), w.Int(j)));
                    }
                });
            }

            return (nexts.Aggregate(w.Int(0), (a, b) => w.Op(BinaryKind.Add, a, b)), amounts);
        }
    }
}
