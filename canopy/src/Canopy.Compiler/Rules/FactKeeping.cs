using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Where a plan keeps each of its facts, as far as what it does with them decides that. All plans of a program are looked at together.

/// <summary>One of the targets that facts are kept for, each on its own.</summary>
[Table] public readonly partial record struct ForTarget(Target Of);

/// <param name="IsSolved">Whether it is a solution, whose rules are no longer looked at one by one.</param>
/// <param name="IsMerged">Whether steps are merged into larger kernels.</param>
[Table] public readonly partial record struct KeptPlan(bool IsSolved, bool IsMerged, Range<ForTarget> All);

/// <summary>A rule or a solution of a step.</summary>
/// <param name="Step">The number of the step, as <see cref="Time.Step"/> has it.</param>
[Table] public readonly partial record struct PlanStepPart(Ref<KeptPlan> In, int Step, Ref<Owner> Owner);

/// <summary>A row function that something in a plan calls.</summary>
[Table] public readonly partial record struct PlanCalls(Ref<KeptPlan> In, Ref<Owner> Function);

/// <summary>A table or a fact of a plan.</summary>
/// <param name="IsOutput">Whether the plan gives it out.</param>
[Table] public readonly partial record struct PlanFact(Ref<KeptPlan> In, Ref<Declared> Table, bool IsOutput);

/// <summary>That the ranges of a column cover a table exactly, one after another.</summary>
[Table] public readonly partial record struct PlanCover(Ref<KeptPlan> In, Ref<Declared> Owner, Ref<Name> Column, Ref<Declared> Table);

/// <summary>Everything that a plan has: what its steps do, and the row functions.</summary>
[Fact(Combine.Any)] public readonly partial record struct PlanOwner(Ref<KeptPlan> In, Ref<Owner> Owner);

/// <summary>A rule, or one of the results of a solution, that makes a fact.</summary>
[Fact(Combine.Any)] public readonly partial record struct MadeAt(Ref<PlanFact> Fact, int Step, Ref<Node> Maker);

[Fact(Combine.Min)] public readonly partial record struct FirstMaking(Ref<PlanFact> Fact, int Step);

[Fact(Combine.Max)] public readonly partial record struct LastMaking(Ref<PlanFact> Fact, int Step);

/// <summary>The last repeat that makes a fact.</summary>
[Fact(Combine.Max)] public readonly partial record struct LastGrowing(Ref<PlanFact> Fact, int Step);

/// <summary>That a repeat makes facts that refer to each other.</summary>
[Fact(Combine.Any)] public readonly partial record struct GrowsNested(Ref<Together> Repeat);

[Fact(Combine.Any)] public readonly partial record struct IsGrownNested(Ref<PlanFact> Fact);

[Fact(Combine.Sum)] public readonly partial record struct MakerCount(Ref<PlanFact> Fact, int Makers);

/// <summary>That a rule asks for the fact of a row.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAskedFor(Ref<PlanFact> Fact);

/// <summary>That something goes over the rows of a table, refers to them or gives them out.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsRows(Ref<PlanFact> Table);

/// <summary>The variable of a solution that goes through each row of a table once and in order, if there is one.</summary>
[Fact(Combine.Any)] public readonly partial record struct RowOnce(Ref<KeptPlan> In, Ref<Node> Solved, Ref<Node> Row);

/// <summary>
/// That one rule goes over a table once and says for each of its rows what the fact is. Then each row has its place, and no other row has
/// anything to do with it.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct IsByRow(Ref<PlanFact> Fact);

/// <summary>That a relation gives each row of a table at most once, and which variable that row is.</summary>
[Fact(Combine.Any)] public readonly partial record struct RowsOnce(Ref<Node> Relation, Ref<Node> Row);

/// <summary>That it may leave some out, and that they may not come in their order.</summary>
[Fact(Combine.Any)] public readonly partial record struct LeavesRowsOut(Ref<Node> Relation);

[Fact(Combine.Any)] public readonly partial record struct MovesRows(Ref<Node> Relation);

/// <summary>
/// That one rule gives a fact of the row for each row at most once, so nothing has to be combined: its values only go to the places of the rows.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct IsScattered(Ref<PlanFact> Fact);

/// <summary>That the rule may leave rows of the table out.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasGaps(Ref<PlanFact> Fact);

/// <summary>That its rows may come in another order than that of the rows they are about.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOutOfOrder(Ref<PlanFact> Fact);

/// <summary>An order whose first key is the row itself, rising.</summary>
[Fact(Combine.Any)] public readonly partial record struct OrdersByRow(Ref<Node> Relation);

/// <summary>What a plan does with one of its facts. See <see cref="FactIn"/>.</summary>
[Fact(Combine.Any)] public readonly partial record struct FactUse(
    Ref<KeptPlan> In, Ref<Declared> Fact, Target On, bool IsDirect, bool HasPlaces, bool IsOfOneRule, bool IsByRow, int First, int Last, int GrownAt, bool IsGrownInOrder, bool IsRead, bool HasTable,
    FinishingWay Way);

// Which rules give a fact of each row at most once, and how their rows come.

static class OnceSteps
{
    internal static bool IsStep(NodeKind kind) => kind is NodeKind.Number or NodeKind.RunningTotal or NodeKind.Let or NodeKind.Filter or NodeKind.Present or NodeKind.Exists or NodeKind.Fewer;

    internal static bool Leaves(NodeKind kind) => kind is NodeKind.Filter or NodeKind.Present or NodeKind.Exists or NodeKind.Fewer;

    internal static bool Orders(NodeKind kind) => kind is NodeKind.Number or NodeKind.RunningTotal;
}

[Repeat(BoundedBy = "how deep rules are")]
static class PassingOnce
{
    [Rule] static Facts<RowsOnce> Scanned(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Scan from row in node.First select new RowsOnce(node, row);

    [Rule]
    static Facts<RowsOnce> Passed(Table<Node> nodes, Table<RowsOnce> known) =>
        from node in nodes.Rows where OnceSteps.IsStep(node.Kind) from input in node.First join one in known on input equals one.Relation select new RowsOnce(node, one.Row);

    [Rule] static Facts<LeavesRowsOut> Tested(Table<Node> nodes) => from node in nodes.Rows where OnceSteps.Leaves(node.Kind) select new LeavesRowsOut(node);

    [Rule]
    static Facts<LeavesRowsOut> LeftOutBefore(Table<Node> nodes, Table<LeavesRowsOut> known) =>
        from node in nodes.Rows where OnceSteps.IsStep(node.Kind) from input in node.First join one in known on input equals one.Relation select new LeavesRowsOut(node);
}

static class ByRowOrders
{
    // An order whose first key is the row itself, rising, is that of the rows, whatever came before it.

    [Rule]
    static Facts<OrdersByRow> ByItself(Table<Node> nodes, Table<Inside> parts, Table<RowsOnce> known) =>
        from node in nodes.Rows
        where OnceSteps.Orders(node.Kind)
        join part in parts.Rows on node equals part.Of
        where part.Role == 1 && part.Place == 0 && part.Part.Operator == 0
        from value in part.Part.First
        join one in known on new { Relation = node, Row = value } equals new { one.Relation, one.Row }
        select new OrdersByRow(node);
}

[Repeat(BoundedBy = "how deep rules are")]
static class MovingOnce
{
    [Rule] static Facts<MovesRows> Moved(Table<Node> nodes) => from node in nodes.Rows where OnceSteps.Orders(node.Kind) && !node.OrdersByRow select new MovesRows(node);

    [Rule]
    static Facts<MovesRows> MovedBefore(Table<Node> nodes, Table<MovesRows> known) =>
        from node in nodes.Rows where OnceSteps.IsStep(node.Kind) && !OnceSteps.Orders(node.Kind) from input in node.First join one in known on input equals one.Relation select new MovesRows(node);
}

/// <summary>Finds which rows each rule gives, and in what order.</summary>
[Stage(Reads = [typeof(Node), typeof(Inside)], Rules = [typeof(PassingOnce), typeof(ByRowOrders), typeof(MovingOnce)])]
public static class OnceRows;

[Stage(Reads = [
    typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(ForTarget), typeof(KeptPlan), typeof(PlanStepPart), typeof(PlanCalls),
    typeof(PlanFact), typeof(PlanCover), typeof(OneWordType), typeof(RowsOnce), typeof(LeavesRowsOut), typeof(MovesRows)])]
public static class FactKeeping
{
    [Rule] static Facts<PlanOwner> OfSteps(Table<PlanStepPart> all) => from one in all select new PlanOwner(one.In, one.Owner);

    [Rule] static Facts<PlanOwner> OfFunctions(Table<PlanCalls> all) => from one in all select new PlanOwner(one.In, one.Function);

    [Rule] static Facts<HasOneWord> Words(Table<OneWordType> all) => from one in all select new HasOneWord(one.Type);

    // Who makes facts.

    [Rule]
    static Facts<MadeAt> Makers(Table<Inside> parts, Table<PlanStepPart> steps, Table<PlanFact> facts) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.Emit && part.Of.Kind is NodeKind.Rule or NodeKind.Result
        from table in part.Part.Declared
        join step in steps on part.Of.Owner equals step.Owner
        join fact in facts.Rows on new { step.In, Table = table } equals new { fact.In, fact.Table }
        select new MadeAt(fact, step.Step, part.Of);

    [Rule] static Facts<FirstMaking> First(Table<MadeAt> all) => from one in all select new FirstMaking(one.Fact, one.Step);

    [Rule] static Facts<LastMaking> Last(Table<MadeAt> all) => from one in all select new LastMaking(one.Fact, one.Step);

    [Rule] static Facts<LastGrowing> LastGrown(Table<MadeAt> all) => from one in all where one.Maker.Owner.In.IsRepeat select new LastGrowing(one.Fact, one.Step);

    [Rule] static Facts<GrowsNested> Nested(Table<MadeAt> all) => from one in all where one.Maker.Owner.In.IsRepeat && one.Fact.Table.Nesting > 0 select new GrowsNested(one.Maker.Owner.In);

    [Rule] static Facts<IsGrownNested> BesideNested(Table<MadeAt> all) => from one in all where one.Step == one.Fact.LastGrowing && one.Maker.Owner.In.GrowsNested select new IsGrownNested(one.Fact);

    [Rule] static Facts<MakerCount> Counted(Table<MadeAt> all) => from one in all group one by one.Fact into makers select new MakerCount(makers.Key, makers.Count());

    // Who needs them.

    [Rule]
    static Facts<IsAskedFor> Asked(Table<Node> nodes, Table<PlanOwner> owners, Table<PlanFact> facts) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.FactOf
        from table in node.Declared
        join owner in owners on node.Owner equals owner.Owner
        join fact in facts.Rows on new { owner.In, Table = table } equals new { fact.In, fact.Table }
        select new IsAskedFor(fact);

    static bool GoesOver(NodeKind kind) => kind is NodeKind.Scan or NodeKind.ColumnOf or NodeKind.SolveDown or NodeKind.SolveUp or NodeKind.Follow or NodeKind.Visit or NodeKind.Collapse;

    /// <summary>The table whose rows a value refers to, if it does.</summary>
    static Ref<Declared>? RowsIn(Ref<Typed> type) => type.Declared is { } table ? table : type.Of is { } inside ? inside.Declared : null;

    [Rule] static Facts<NeedsRows> GivenOut(Table<PlanFact> facts) => from fact in facts.Rows where fact.IsOutput select new NeedsRows(fact);

    [Rule]
    static Facts<NeedsRows> Used(Table<Node> nodes, Table<PlanOwner> owners, Table<PlanFact> facts) =>
        from node in nodes.Rows
        where GoesOver(node.Kind)
        from table in node.Declared
        join owner in owners on node.Owner equals owner.Owner
        join fact in facts.Rows on new { owner.In, Table = table } equals new { fact.In, fact.Table }
        select new NeedsRows(fact);

    [Rule]
    static Facts<NeedsRows> ReferredTo(Table<Node> nodes, Table<PlanOwner> owners, Table<PlanFact> facts) =>
        from node in nodes.Rows
        from type in node.Type
        from table in RowsIn(type)
        join owner in owners on node.Owner equals owner.Owner
        join fact in facts.Rows on new { owner.In, Table = table } equals new { fact.In, fact.Table }
        select new NeedsRows(fact);

    [Rule]
    static Facts<NeedsRows> InColumns(Table<PlanFact> tables, Table<PlanFact> facts) =>
        from one in tables
        from column in one.Table.Columns.Rows
        from table in RowsIn(column.Type)
        join fact in facts.Rows on new { one.In, Table = table } equals new { fact.In, fact.Table }
        select new NeedsRows(fact);

    // One fact for each row.

    [Rule]
    static Facts<RowOnce> Itself(Table<PlanStepPart> steps) =>
        from one in steps where one.Owner.Kind == OwnerKind.Solution from rows in one.Owner.Root.First where rows.Kind == NodeKind.Scan from row in rows.First select new RowOnce(one.In, one.Owner.Root, row);

    [Rule]
    static Facts<RowOnce> InRanges(Table<PlanStepPart> steps, Table<PlanCover> covers) =>
        from one in steps
        where one.Owner.Kind == OwnerKind.Solution
        from rows in one.Owner.Root.First
        where rows.Kind == NodeKind.Expand
        from range in rows.Second
        where range.Kind == NodeKind.ColumnOf
        from owner in range.Declared
        from column in range.Name
        join cover in covers on new { one.In, Owner = owner, Column = column } equals new { cover.In, cover.Owner, cover.Column }
        from row in rows.Third
        select new RowOnce(one.In, one.Owner.Root, row);

    [Rule]
    static Facts<IsByRow> ByRows(Table<MadeAt> all, Table<RowOnce> rows, Table<Inside> columns) =>
        from one in all
        where one.Maker.Kind == NodeKind.Result && one.Fact.MakerCount == 1
        from output in one.Maker.Second
        join column in columns.Rows on output equals column.Of
        where column.Role == 0 && column.Place == 0
        join row in rows on new { one.Fact.In, Solved = one.Maker.Owner.Root, Row = column.Part } equals new { row.In, row.Solved, row.Row }
        select new IsByRow(one.Fact);

    [Rule]
    static Facts<IsScattered> Scattered(Table<MadeAt> all, Table<Inside> columns, Table<RowsOnce> rows) =>
        from one in all
        where one.Maker.Kind == NodeKind.Rule && one.Fact.MakerCount == 1 && one.Fact.LastGrowing is null && IsAboutRow(one.Fact.Table) && one.Fact.Table.Nesting == 0 && one.Fact.Table.Limit == 0
        from relation in one.Maker.First
        from output in one.Maker.Second
        join column in columns.Rows on output equals column.Of
        where column.Role == 0 && column.Place == 0
        join row in rows on new { Relation = relation, Row = column.Part } equals new { row.Relation, row.Row }
        select new IsScattered(one.Fact);

    [Rule]
    static Facts<HasGaps> Gaps(Table<MadeAt> all) => from one in all where one.Maker.Kind == NodeKind.Rule from relation in one.Maker.First where relation.LeavesRowsOut select new HasGaps(one.Fact);

    [Rule]
    static Facts<IsOutOfOrder> Unordered(Table<MadeAt> all) => from one in all where one.Maker.Kind == NodeKind.Rule from relation in one.Maker.First where relation.MovesRows select new IsOutOfOrder(one.Fact);

    // Where each is.

    static bool IsAboutRow(Ref<Declared> fact) => fact.IsFact && fact.Combine != Combining.Union && fact.Keys == 1 && fact.Columns.At(0) is { } key && key.Type.Form == TypeForm.Ref;

    /// <summary>Whether values of the fact can be combined in place, because one word orders them.</summary>
    static bool IsReducible(Ref<Declared> fact) =>
        IsAboutRow(fact) && fact.Nesting == 0
        && (fact.Combine == Combining.Sum
            || (fact.Combine != Combining.Only && (fact.Columns.At(fact.Keys) is { } value ? value.Type.HasOneWord : fact.Combine == Combining.Any)));

    // What a device does another way. A card puts a value that must be one in its place only if one rule goes over the rows.
    static bool PutsOnlyByRow(Target target) => target switch { Target.Cpu => false, Target.Cuda => true, _ => true };

    // A card makes no table of what it keeps at places that a rule goes over once.
    static bool LeavesOutTables(Target target) => target switch { Target.Cpu => false, Target.Cuda => true, _ => true };

    /// <summary>Whether a fact needs no table, because rules only ask for that of a row they have. Then it stays at that row's place, and is read with one look.</summary>
    static bool IsDirect(Ref<PlanFact> fact, Target target) =>
        fact.In.IsSolved && IsAboutRow(fact.Table) && fact.Table.Nesting == 0 && !fact.NeedsRows && fact.LastGrowing is null
        && (IsReducible(fact.Table) || (fact.Table.Combine == Combining.Only && (!PutsOnlyByRow(target) || fact.IsByRow)));

    /// <summary>
    /// Whether rules give what they make of a fact straight to its places. In a program that is not solved they do not, so that how much each
    /// rule made can be counted.
    /// </summary>
    static bool HasPlaces(Ref<PlanFact> fact, Target target) =>
        IsDirect(fact, target) || (fact.In.IsSolved && IsReducible(fact.Table) && fact.LastGrowing is null && !IsOnlyScattered(fact, target));

    // The CPU leaves out rows of a fact with gaps that come out of order as it does for a fact of many rules. A card scatters those too.
    static bool ScattersSome(Target target) => target switch { Target.Cpu => false, Target.Cuda => true, _ => true };

    /// <summary>Whether the table of a fact is made without combining anything.</summary>
    static bool IsOnlyScattered(Ref<PlanFact> fact, Target target) => fact.In.IsMerged && fact.IsScattered && (ScattersSome(target) || !fact.HasGaps || !fact.IsOutOfOrder);

    /// <summary>How the table of a fact is made, if what rules make of it is not in order already.</summary>
    static FinishingWay WayOf(Ref<PlanFact> fact, Target target) =>
        fact.In.IsMerged && IsDirect(fact, target) ? FinishingWay.InPlace
        : IsOnlyScattered(fact, target) ? (!fact.IsOutOfOrder ? FinishingWay.AsItIs : fact.HasGaps ? FinishingWay.ScatteredSome : FinishingWay.Scattered)
        : fact.In.IsMerged && IsReducible(fact.Table) ? FinishingWay.ByPlace
        : fact.In.IsMerged && IsAboutRow(fact.Table) && fact.Table.Combine != Combining.Sum && fact.Table.Nesting == 0 ? FinishingWay.ByRow
        : fact.Table.Combine != Combining.Union ? FinishingWay.Sorted
        : fact.Table.Limit == 0 ? FinishingWay.SortedSet : FinishingWay.LimitedSet;

    [Rule]
    static Facts<FactUse> Uses(Table<PlanFact> facts) =>
        from fact in facts.Rows
        where fact.Table.IsFact
        from target in fact.In.All.Rows
        select new FactUse(
            fact.In, fact.Table, target.Of, IsDirect(fact, target.Of), HasPlaces(fact, target.Of), fact.MakerCount == 1, fact.IsByRow, fact.FirstMaking ?? 0, fact.LastMaking is { } last ? last + 1 : 0, fact.LastGrowing ?? -1,
            fact.LastGrowing is not null && (fact.IsGrownNested ? fact.Table.Nesting > 0 : IsAboutRow(fact.Table)), fact.IsAskedFor, !(LeavesOutTables(target.Of) && IsDirect(fact, target.Of) && fact.IsByRow), WayOf(fact, target.Of));
}

/// <summary>Finds where plans keep their facts.</summary>
[Pipeline(
    Inputs = [
        typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(ForTarget), typeof(KeptPlan), typeof(PlanStepPart), typeof(PlanCalls),
        typeof(PlanFact), typeof(PlanCover), typeof(OneWordType), typeof(GrowsHere), typeof(byte)],
    Stages = [typeof(OnceRows), typeof(FactKeeping), typeof(RuleCutting)],
    Outputs = [typeof(FactUse), typeof(RowOnce), typeof(RuleCut), typeof(NameGivenUp), typeof(KeptAcross)])]
public static partial class FactPlacing;
