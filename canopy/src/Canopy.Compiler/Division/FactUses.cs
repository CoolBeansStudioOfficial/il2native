using Canopy.Compiler.Plan;
using FinishingWay = Canopy.Compiler.Rules.FinishingWay;
using Time = Canopy.Compiler.Rules.Time;

namespace Canopy.Compiler.Division;

/// <summary>What a plan does with its facts, as far as that decides where they are kept.</summary>
sealed class FactUses(Pipeline plan, Layouts layouts, bool isGpu)
{
    readonly HashSet<string> needsTable = NeedingTable(plan);
    readonly HashSet<string> read = [.. Nodes.All(plan.Contents).OfType<FactOf>().Select(f => f.Fact)];
    readonly Dictionary<string, int> rules = plan.Contents.Stages.SelectMany(s => s.Steps).SelectMany(Reading.Model.RulesOf).Select(r => r.Output).OfType<Emit>().GroupBy(e => e.Fact).ToDictionary(g => g.Key, g => g.Count());
    readonly HashSet<string> grows = [.. plan.Contents.Stages.SelectMany(s => s.Steps).OfType<Repeat>().SelectMany(r => r.Grows)];
    readonly IReadOnlyList<Solved> solved = [.. plan.Contents.Stages.SelectMany(s => s.Steps).OfType<Solved>()];

    /// <summary>Whether the plan is a solution, whose rules are no longer looked at one by one.</summary>
    public bool IsSolved { get; } = plan.Contents.Stages is [{ Name: Solving.Solver.StageName }];

    /// <summary>Whether values of a type can be combined in place, because one word orders them.</summary>
    public bool IsReducible(Combining combine, PlanType? type) => IsReducible(layouts, combine, type);

    public static bool IsReducible(Layouts layouts, Combining combine, PlanType? type) => combine switch
    {
        Combining.Sum => true,
        Combining.Any when type is null => true,
        Combining.Any or Combining.All or Combining.Min or Combining.Max => type is not null && HasOneWord(layouts, type),
        _ => false,
    };

    /// <summary>Whether one word orders the values of a type, which are one number.</summary>
    public static bool HasOneWord(Layouts layouts, PlanType type) => type is not OptionalType && layouts.Leaves(type) is [not (Primitive.I64 or Primitive.U64 or Primitive.F32 or Primitive.F64)];

    public bool IsReducible(FactTable fact) => fact.AtMostOnePerRow && fact.Nesting == 0 && IsReducible(fact.Combine, fact.HasValue ? fact.Columns[fact.Keys].Type : null);

    /// <summary>
    /// Whether a fact needs no table, because rules only ask for that of a row they have. Then it stays at that row's place, and
    /// is read with one look.
    /// </summary>
    public bool IsDirect(FactTable fact) =>
        IsSolved && fact.AtMostOnePerRow && fact.Nesting == 0 && !needsTable.Contains(fact.Name)
        && (IsReducible(fact) || (fact.Combine == Combining.Only && (!isGpu || IsDecidedByRow(fact)))) && !grows.Contains(fact.Name);

    /// <summary>
    /// Whether rules give what they make of a fact straight to its places. In a program that is not solved they do not, so
    /// that how much each rule made can be counted.
    /// </summary>
    public bool GoesToPlaces(FactTable fact) => IsDirect(fact) || (IsSolved && IsReducible(fact) && !grows.Contains(fact.Name));

    public bool IsOnlyRule(string fact) => rules.GetValueOrDefault(fact) == 1;

    /// <summary>How the table of a fact is made, if what rules make of it is not in order already.</summary>
    public FinishingWay WayOf(FactTable fact, bool isMerged) =>
        isMerged && IsDirect(fact) ? FinishingWay.InPlace
        : isMerged && IsReducible(fact) ? FinishingWay.ByPlace
        : isMerged && fact.AtMostOnePerRow && fact.Combine != Combining.Sum && fact.Nesting == 0 ? FinishingWay.ByRow
        : fact.Combine != Combining.Union ? FinishingWay.Sorted
        : fact.Limit == 0 ? FinishingWay.SortedSet : FinishingWay.LimitedSet;

    /// <summary>Whether a solution stores a fact where it is asked for, so that nothing has to finish it.</summary>
    public bool StaysInPlace(FactTable fact) => isGpu && IsDirect(fact) && IsDecidedByRow(fact);

    /// <summary>
    /// The first step that makes a fact, and the one after which it is finished, and that of the last repeat that makes it, or -1. All are as in <see cref="Time.Step"/>.
    /// With whether that repeat leaves its rows different and in order.
    /// </summary>
    public (int First, int Last, int GrownAt, bool IsInOrder) StepsOf(FactTable fact)
    {
        var steps = PlanDivision.StepsOf(plan).Where(s => Reading.Model.RulesOf(s.Step).Any(r => r.Output is Emit emit && emit.Fact == fact.Name)).ToList();
        if (steps.Count == 0) return (0, 0, -1, false);
        var grown = steps.LastOrDefault(s => s.Step is Repeat);
        var isNested = grown.Step is Repeat repeat && plan.Contents.Tables.OfType<FactTable>().Any(t => t.Nesting > 0 && repeat.Grows.Contains(t.Name));
        return (2 * steps[0].Number + 1, 2 * steps[^1].Number + 2, grown.Step is null ? -1 : 2 * grown.Number + 1, isNested ? fact.Nesting > 0 : fact.AtMostOnePerRow);
    }

    /// <summary>Whether a rule asks for the fact of a row.</summary>
    public bool IsRead(FactTable fact) => read.Contains(fact.Name);

    /// <summary>
    /// Whether one rule goes over a table once and says for each of its rows what the fact is. Then each row has its place, and
    /// no other row has anything to do with it.
    /// </summary>
    bool IsDecidedByRow(FactTable fact) => IsOnlyRule(fact.Name) && solved.Any(s => s.Results.Any(r => IsDecidedByRow(s, r, fact)));

    public bool IsDecidedByRow(Solved solved, Result result, FactTable fact) =>
        result.Output is Emit emit && emit.Fact == fact.Name && RowOf(solved) is { } row && emit.Columns[0].Equals(row) && IsOnlyRule(fact.Name);

    /// <summary>The variable that goes through each row of a table once and in order, if there is one.</summary>
    public Local? RowOf(Solved solved) => solved.Rows switch
    {
        Scan scan => scan.Row,
        Expand { Input: Scan owner, Range: ColumnOf { Type: RangeType { Table: var table } } column } expand
            when plan.Assumes.Contains(new(owner.Table, column.Name, table)) => expand.Row,
        _ => null,
    };

    /// <summary>The tables whose rows something goes over, refers to or puts out.</summary>
    static HashSet<string> NeedingTable(Pipeline plan)
    {
        var types = plan.Contents.Types.OfType<StructDeclaration>().SelectMany(s => s.Fields.Select(f => f.Type)).Concat(plan.Contents.Tables.SelectMany(t => t.Columns.Select(c => c.Type))).ToList();
        var needed = new HashSet<string>(plan.Outputs);
        foreach (var node in Nodes.All(plan.Contents))
        {
            if (node is Expr expr) types.Add(expr.Type);
            if (node switch { Scan scan => scan.Table, ColumnOf column => column.Table, SolveDown down => down.Table, SolveUp up => up.Table, Follow follow => follow.Table, Visit visit => visit.Table, Collapse collapse => collapse.Table, _ => null } is { } table) needed.Add(table);
            if (node is Collapse links) needed.Add(links.Links);
        }

        foreach (var type in types) Learn(type);
        return needed;

        void Learn(PlanType type)
        {
            switch (type)
            {
                case RefType row: needed.Add(row.Table); break;
                case RangeType range: needed.Add(range.Table); break;
                case SetType set: Learn(set.Of); break;
                case OptionalType optional: Learn(optional.Of); break;
            }
        }
    }
}
