using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Emit = Canopy.Compiler.Plan.Emit;
using Fold = Canopy.Compiler.Rules.Fold;
using Result = Canopy.Compiler.Plan.Result;

namespace Canopy.Compiler.Division;

/// <summary>What the kernels of the general form do on graphics cards, by the numbers that <see cref="FoldDividing"/> gives them.</summary>
sealed partial class Divider
{
    /// <summary>How many values all that is carried can have together.</summary>
    public static int StatesOf(Solved solved, Layouts layouts) =>
        solved.Parts.OfType<CarriedState>().Aggregate(1, (all, s) => Math.Min(all * new States(layouts, s.Before.Type).Count, 1 << 16));

    /// <summary>Adds the commands of a fold, and remembers where its results are.</summary>
    void Take(PlanDivision.Step step, Solved solved, PlanDivision.Folded folded)
    {
        Add(step);
        var n = folded.Solution;
        int Of(Label name) => NumberOf(step.Partition, name);
        foreach (var result in folded.Results.OrderBy(r => r.Goes != Landing.Place))
        {
            var (made, i) = (solved.Results[result.Number], result.Number);
            if (result.Goes == Landing.Bytes)
            {
                rules.Add((made.Rule, Of(Fold.Size(n, i)), Of(Fold.Bytes(n, i)), One));
                continue;
            }

            var (fact, into) = (Fact(((Emit)made.Output).Fact), folded.Into[i]);
            IReadOnlyList<int> Columns(Func<int, Label> of) => [.. ColumnsOf(fact, part => part).Where(part => part > into.Skipped * 64).Select(part => Of(of(part)))];
            if (result.Goes == Landing.OwnPlace)
                layouts.Tables.Add(fact.Name, new(fact, never, ColumnsFor(fact))
                {
                    Direct = new(result.IsEvery ? Direct.Always : into.IsFlagged ? Of(into.Flags) : -1, Columns(part => Fold.Column(n, folded.HasMaps, i, part)), IsWord: false),
                });
            Keep(
                made, result.Goes, into.IsAppended ? Of(into.Rows) : -1, RowNumber,
                into.IsAppended ? Columns(part => into.IsTaken ? Fold.Taken(n, i, part) : Fold.Column(n, folded.HasMaps, i, part)) : [], result.IsFinal);
        }
    }

    /// <summary>Adds the kernels of a fold.</summary>
    KernelReads AddFold(int partition, PlanDivision.Folded folded, PlanDivision.Told told, Solved solved, int rows, IReadOnlyList<int> writes)
    {
        var stored = folded.Results.Where(r => r.Goes != Landing.Place).ToList();
        var types = solved.Parts.OfType<CarriedTotal>().Select(t => t.Before.Type).ToList();
        Value Number(Leaf leaf) => new(new PrimitiveType(Primitive.I32), [leaf]);
        return card.AddFold(
            rows, StatesOf(solved, layouts), [.. types.Select(_ => true), .. stored.Where(r => r.IsCounted).Select(_ => false)], writes,
            [.. stored.Select(r => r.IsCounted ? types.Count + stored.Count(o => o.IsCounted && o.Number < r.Number) : -1)], w => Tell(w, partition, told, 0)[0],
            (w, state) => Apart(Tell(w, partition, told, 1, Number(state))),
            (w, state, before) => Apart(Tell(w, partition, told, 2, [Number(state), .. before.Select((leaf, i) => i < types.Count ? new Value(types[i], [leaf]) : Number(leaf))])));

        static (Leaf, IReadOnlyList<Leaf>) Apart(IReadOnlyList<Leaf> given) => (given[0], [.. given.Skip(1)]);
    }
}
