using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Landing = Canopy.Compiler.Rules.Landing;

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
    /// <param name="arePlain">Whether all that is done for a row is quick, and only with what the row itself has.</param>
    /// <param name="isTabled">Whether a table finds its state, which the kernel that goes along the rows then has in a column.</param>
    /// <param name="puts">Where each result goes, and its columns.</param>
    /// <param name="changes">The columns of places that results go to.</param>
    KernelReads AddAlong(Solved solved, int partition, PlanDivision.Told told, bool arePlain, bool isTabled, IReadOnlyList<(Landing Goes, IReadOnlyList<int> Columns)> puts, IReadOnlyList<int> changes, bool isMeasure)
    {
        var states = solved.Parts.OfType<CarriedState>().Where(s => !s.Restarts && (isMeasure || !isTabled)).Select(s => (s.Before.Type, layouts.Leaves(s.Before.Type).Count)).ToList();
        var totals = solved.Parts.OfType<CarriedTotal>().Select(t => t.Before.Type).ToList();
        return cpu.AddAlong(
            [.. states.SelectMany(s => layouts.Leaves(s.Type)), .. totals.Select(_ => Primitive.I64)], w => [.. Tell(w, partition, told, 0).Select(w.Keep)],
            (w, carried) => Tell(w, partition, told, 1, [.. ValuesOf(carried)]),
            isMeasure ? [] : [.. puts.Select(p => p.Goes == Landing.Bytes ? null : p.Goes == Landing.Every ? [] : p.Columns)],
            isMeasure ? [] : [.. puts.Where(p => p.Goes == Landing.Every).SelectMany(p => p.Columns), .. changes], arePlain);

        IEnumerable<Value> ValuesOf(IReadOnlyList<Leaf> carried)
        {
            var at = 0;
            foreach (var (type, count) in states)
            {
                yield return new(type, [.. carried.Skip(at).Take(count)]);
                at += count;
            }

            foreach (var type in totals) yield return new(type, [carried[at++]]);
        }
    }
}
