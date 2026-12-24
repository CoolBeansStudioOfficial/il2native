using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>
/// Closures among the repeats that are made at once: facts of two numbers, of which rules only ever go on from the second one along links. A device can then
/// also find for each place which starts lead there, for many starts at a time.
/// </summary>
sealed partial class Divider
{
    /// <summary>What a repeat goes along.</summary>
    /// <param name="Kept">Which column of the fact stays the same, and the start is.</param>
    /// <param name="Join">The join of facts and links.</param>
    /// <param name="Side">Which of its sides the links are, and where each begins and leads.</param>
    sealed record Closure(int Kept, Join Join, int Side, Expr From, Expr To);

    /// <summary>What a repeat goes along if it is a closure and nothing else, or null.</summary>
    static Closure? ClosureOf(IReadOnlyList<Rule> repeat, FactTable fact, Layouts layouts)
    {
        bool ReadsIt(object part) => Nodes.All(part).Any(n => n is Scan scan && scan.Table == fact.Name || n is FactOf of && of.Fact == fact.Name || n is ColumnOf column && column.Table == fact.Name);
        if (fact.Columns.Count != 2 || fact.Limit != 0 || fact.Nesting != 0 || fact.Combine == Combining.Union || fact.Keys != 2 || fact.Columns.Any(c => !IsOneNumber(c.Type, layouts))) return null;
        if (repeat.Where(r => ReadsIt(r.Rows) || ReadsIt(r.Output)).ToList() is not [var rule]) return null;

        // Every name after the join is replaced by what it stands for.
        var (names, rows) = (new Dictionary<int, Expr>(), rule.Rows);
        var lets = new Stack<Let>();
        for (; rows is Let let; rows = let.Input) lets.Push(let);
        foreach (var let in lets) names[let.Variable.Id] = Nodes.Replace(let.Value, names);
        if (rows is not Join { LeftKeys.Count: 1 } join) return null;
        var (known, links, at, from) = join.Left is Scan { Table: var left } && left == fact.Name ? (join.Left, join.Right, join.LeftKeys[0], join.RightKeys[0]) : (join.Right, join.Left, join.RightKeys[0], join.LeftKeys[0]);
        if (known is not Scan scan || scan.Table != fact.Name || ReadsIt(links) || !IsOneNumber(from.Type, layouts)) return null;
        int Which(Expr expr) => expr is ColumnOf { Row: Local row } column && row.Equals(scan.Row) ? fact.Columns.ToList().FindIndex(c => c.Name == column.Name) : -1;
        var emit = ((Emit)rule.Output).Columns.Select(c => Nodes.Replace(c, names)).ToList();
        var moved = Which(at);
        if (moved < 0 || Which(emit[1 - moved]) != 1 - moved || Nodes.All(emit[moved]).OfType<Local>().Any(l => l.Equals(scan.Row)) || Nodes.All(emit[moved]).Any(n => n is FactOf or ColumnOf { Row: not Local } && ReadsIt(n))) return null;
        return new(1 - moved, join, links == join.Right ? 0 : 1, from, emit[moved]);
    }

    /// <summary>Whether two values are the same if and only if what is stored of them is, in 32 bits.</summary>
    static bool IsOneNumber(PlanType type, Layouts layouts) => type is RefType || (layouts.Structure(type) is null && type is not OptionalType && layouts.Leaves(type) is [Primitive.I32 or Primitive.U32]);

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
        if (closure.Count > 0) Command(CommandKind.Close, named[new(Parameter.ConcatTotal, place, 0)], closure.ToList());
    }

    /// <summary>Adds the commands that find the links of a closure, and says what a <see cref="CommandKind.Flow"/> has to know of it.</summary>
    IReadOnlyList<int> Closing(PlanDivision.Step step, FactTable table, IReadOnlyList<int> candidates)
    {
        // What is found that way is in order and different, so nothing else may be put to it afterwards. Tables are finished right after a step.
        if (uses.Of(table.Name) is not { Way: FinishingWay.Sorted } use || use.Last != now + 1) return [];
        if (ClosureOf([.. step.Rules.Select(r => r.Rule)], table, layouts) is not { } closure) return [];
        // Links of which some are filtered out are not taken this way.
        var sought = divided.Sides[(divided.Parts.Index().First(p => ReferenceEquals(p.Item, closure.Join)).Index, closure.Side)];
        if (sought.Steps.Any(s => divided.Parts[s] is not Let)) return [];
        var route = RouteOf(step.Partition, sought);
        var (from, to) = (Column(), Column());
        var rows = route.From;
        Apply(rows, [from, to], w =>
        {
            foreach (var each in route.Steps) each.Define!(w);
            w.Store([from], w.Evaluate(closure.From));
            w.Store([to], w.Evaluate(closure.To));
        });
        var (found, columns) = (Count(), new[] { Column(), Column() });
        closed[table.Name] = (found, columns);
        int Turned(int column) => layouts.Leaves(table.Columns[column].Type) is [Primitive.I32] && table.Columns[column].Type is not RefType ? 1 : 0;
        return [closure.Kept, 1 - closure.Kept, candidates[closure.Kept], candidates[1 - closure.Kept], rows.Rows, from, to, Turned(closure.Kept), Turned(1 - closure.Kept), found, .. columns];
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
