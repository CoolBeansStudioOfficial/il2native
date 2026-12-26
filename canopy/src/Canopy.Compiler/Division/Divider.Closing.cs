using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>
/// Closures among the repeats that are made at once: facts of two numbers, of which rules only ever go on from the second one along links. A device can then
/// also find for each place which starts lead there, for many starts at a time.
/// </summary>
sealed partial class Divider
{
    /// <summary>
    /// The same before rounds on a processor. The command that finds the facts there takes what was found before as nothing if it does,
    /// and the rounds that follow find nothing.
    /// </summary>
    void CloseBefore(PlanDivision.Step step, int partition)
    {
        var number = step.Grows.Single();
        var table = (FactTable)divided!.Declared[divided.Grown[number]];
        var place = Repeating.CandidatesAt(number);
        var closure = Closing(step, table, ColumnsAt(partition, new(Parameter.ConcatTo, place, 0), table));
        Command(CommandKind.Close, named[new(Parameter.ConcatTotal, place, 0)], closure.ToList());
    }

    /// <summary>Adds the commands that find the links of a closure, and says what a <see cref="CommandKind.Flow"/> has to know of it.</summary>
    IReadOnlyList<int> Closing(PlanDivision.Step step, FactTable table, IReadOnlyList<int> candidates)
    {
        // Rules say which repeats are closures.
        if (!divided!.Closures.TryGetValue((step.Partition, now), out var closure)) return [];
        var route = RouteOf(step.Partition, divided.Sides[(closure.Join.Index, closure.Side)]);
        var (from, to) = (Column(), Column());
        var rows = route.From;

        // Rules say the body, which stores into these two.
        named[closure.Body with { As = Parameter.ApplyWrites, Part = 1 }] = from;
        named[closure.Body with { As = Parameter.ApplyWrites, Part = 2 }] = to;
        Apply(rows, [from, to], w => Tell(w, step.Partition, divided.Tells[(step.Partition, closure.Body)]));
        var (found, columns) = (Count(), new[] { Column(), Column() });
        closed[table.Name] = (found, columns);

        // What rules say of it to the kernel of a flow is called by these.
        foreach (var (number, i) in ((int[])[found, .. columns]).Index()) named[closure.Body with { As = Parameter.CloseClosure, Part = i + 1 }] = number;
        return [closure.Kept, 1 - closure.Kept, candidates[closure.Kept], candidates[1 - closure.Kept], rows.Rows, from, to, closure.IsKeptSigned ? 1 : 0, closure.IsMovedSigned ? 1 : 0, found, .. columns];
    }

    /// <summary>The facts of closures if they are found as bits: how many, and their columns. Otherwise there are none here.</summary>
    readonly Dictionary<string, (int Rows, IReadOnlyList<int> Columns)> closed = [];

    /// <summary>Puts together what was found either way. One of them is empty.</summary>
    void TakeClosed(FactTable fact)
    {
        if (!closed.Remove(fact.Name, out var found)) return;
        var table = layouts.Tables[fact.Name];
        var (rows, columns) = (Count(), found.Columns.Select(_ => Column()).ToList());
        Command(CommandKind.Concat, (int[])[table.Rows, found.Rows], (IReadOnlyList<int>[])[[.. table.Columns.SelectMany(c => c)], found.Columns], rows, columns);
        layouts.Tables[fact.Name] = new(fact, rows, [.. columns.Select(c => (IReadOnlyList<int>)[c])]);
    }
}
