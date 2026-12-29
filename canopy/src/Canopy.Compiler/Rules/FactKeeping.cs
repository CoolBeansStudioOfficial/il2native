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

/// <summary>What a plan says is known of one of its tables. See <see cref="Known"/>.</summary>
[Table] public readonly partial record struct PlanKnown(Ref<KeptPlan> In, Ref<Declared> Table, KnownKind Kind, int First, int Count);

/// <summary>That the rules give each value of the first column of a fact at most once.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOnceByFirst(Ref<PlanFact> Fact);

/// <summary>That they give their rows in its order.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSortedByFirst(Ref<PlanFact> Fact);

/// <summary>That every value that it can have is there.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsCompleteByFirst(Ref<PlanFact> Fact);

/// <summary>That no two rows of the table have the same in it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUniqueByFirst(Ref<PlanFact> Fact);

/// <summary>That the rules give pairs of rows, the first two columns, each once and in their order.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOfPairs(Ref<PlanFact> Fact);

/// <summary>That no two rows that the rule gives have the same key, the key having several columns.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOnceByKey(Ref<PlanFact> Fact);

/// <summary>That the rows it gives come in the order of their key.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSortedByKey(Ref<PlanFact> Fact);

/// <summary>That a rule, and no solution, makes it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOfRule(Ref<PlanFact> Fact);

/// <summary>That a rule asks for the fact of a row.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAskedFor(Ref<PlanFact> Fact);

/// <summary>That something goes over the rows of a table, refers to them or gives them out.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsRows(Ref<PlanFact> Table);

/// <summary>
/// That one rule goes over a table once and says for each of its rows what the fact is. Then each row has its place, and no other row has
/// anything to do with it.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct IsByRow(Ref<PlanFact> Fact);

/// <summary>What a plan does with one of its facts. See <see cref="FactIn"/>.</summary>
[Fact(Combine.Any)] public readonly partial record struct FactUse(
    Ref<KeptPlan> In, Ref<Declared> Fact, Target On, bool IsDirect, bool HasPlaces, bool IsOfOneRule, bool IsByRow, int First, int Last, int GrownAt, bool IsGrownInOrder, bool IsRead, bool HasTable,
    FinishingWay Way, bool IsSortedByOne, bool IsOfPairs, bool IsKeptAsWord);

[Stage(Reads = [
    typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(ForTarget), typeof(KeptPlan), typeof(PlanStepPart), typeof(PlanCalls),
    typeof(PlanFact), typeof(PlanCover), typeof(HasOneWord), typeof(RowOnce), typeof(PlanKnown)])]
public static class FactKeeping
{
    [Rule] static Facts<PlanOwner> OfSteps(Table<PlanStepPart> all) => from one in all select new PlanOwner(one.In, one.Owner);

    [Rule] static Facts<PlanOwner> OfFunctions(Table<PlanCalls> all) => from one in all select new PlanOwner(one.In, one.Function);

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

    // What is known.

    [Rule]
    static Facts<IsOnceByFirst> OnceKnown(Table<PlanKnown> all, Table<PlanFact> facts) =>
        from one in all.Rows
        where one.Kind == KnownKind.AtMostOnce && one.First == 0 && one.Count == 1
        join fact in facts.Rows on new { one.In, one.Table } equals new { fact.In, fact.Table }
        select new IsOnceByFirst(fact);

    [Rule]
    static Facts<IsSortedByFirst> SortedKnown(Table<PlanKnown> all, Table<PlanFact> facts) =>
        from one in all.Rows
        where one.Kind == KnownKind.Sorted && one.First == 0 && one.Count == 1
        join fact in facts.Rows on new { one.In, one.Table } equals new { fact.In, fact.Table }
        select new IsSortedByFirst(fact);

    [Rule]
    static Facts<IsCompleteByFirst> CompleteKnown(Table<PlanKnown> all, Table<PlanFact> facts) =>
        from one in all.Rows
        where one.Kind == KnownKind.Complete && one.First == 0 && one.Count == 1
        join fact in facts.Rows on new { one.In, one.Table } equals new { fact.In, fact.Table }
        select new IsCompleteByFirst(fact);

    [Rule]
    static Facts<IsUniqueByFirst> UniqueKnown(Table<PlanKnown> all, Table<PlanFact> facts) =>
        from one in all.Rows
        where one.Kind is KnownKind.Unique or KnownKind.AtMostOnce && one.First == 0 && one.Count == 1
        join fact in facts.Rows on new { one.In, one.Table } equals new { fact.In, fact.Table }
        select new IsUniqueByFirst(fact);

    [Rule]
    static Facts<IsOfPairs> PairsKnown(Table<PlanKnown> all, Table<PlanFact> facts) =>
        from one in all.Rows
        where one.Kind == KnownKind.AtMostOnce && one.First == 0 && one.Count == 2
        join fact in facts.Rows on new { one.In, one.Table } equals new { fact.In, fact.Table }
        select new IsOfPairs(fact);

    [Rule]
    static Facts<IsOnceByKey> OnceByKey(Table<PlanKnown> all, Table<PlanFact> facts) =>
        from one in all.Rows
        where one.Kind == KnownKind.AtMostOnce && one.First == 0 && one.Count == Ordering.KeyOf(one.Table)
        join fact in facts.Rows on new { one.In, one.Table } equals new { fact.In, fact.Table }
        select new IsOnceByKey(fact);

    [Rule]
    static Facts<IsSortedByKey> SortedByKey(Table<PlanKnown> all, Table<PlanFact> facts) =>
        from one in all.Rows
        where one.Kind == KnownKind.Sorted && one.First == 0 && one.Count == Ordering.KeyOf(one.Table)
        join fact in facts.Rows on new { one.In, one.Table } equals new { fact.In, fact.Table }
        select new IsSortedByKey(fact);

    [Rule] static Facts<IsOfRule> ByRule(Table<MadeAt> all) => from one in all where one.Maker.Kind == NodeKind.Rule select new IsOfRule(one.Fact);

    // A solution's result, one for each row: see Claiming.
    [Rule] static Facts<IsByRow> ByRows(Table<MadeAt> all) => from one in all where one.Maker.Kind == NodeKind.Result && one.Fact.IsOnceByFirst select new IsByRow(one.Fact);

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

    /// <summary>
    /// Whether one rule gives a fact of the row for each row at most once, so that its values only go to the places of the rows, and nothing is
    /// combined. The CPU leaves out rows of one with gaps as it does for one of many rules.
    /// </summary>
    static bool IsOnlyScattered(Ref<PlanFact> fact, Target target) =>
        fact.In.IsMerged && fact.IsOfRule && fact.IsOnceByFirst && IsAboutRow(fact.Table) && fact.Table.Nesting == 0 && fact.Table.Limit == 0
        && (ScattersSome(target) || fact.IsCompleteByFirst || fact.IsSortedByFirst);

    /// <summary>
    /// Whether what a rule makes is the table already: it gives the first column, or the whole key, in its order and no value of it twice. A set
    /// that rules ask about is found by its keys, which are only made when it is sorted.
    /// </summary>
    static bool IsAsGiven(Ref<PlanFact> fact) =>
        fact.In.IsMerged && fact.IsOfRule && ((fact.IsOnceByFirst && fact.IsSortedByFirst) || (fact.IsOnceByKey && fact.IsSortedByKey)) && !(fact.Table.Combine == Combining.Union && fact.IsAskedFor);

    /// <summary>
    /// Whether rows are in order once they are sorted by the first column alone, as the others follow from it. All columns are then keys, or
    /// values that are added up, and the first is one word.
    /// </summary>
    static bool IsSortedByOne(Ref<PlanFact> fact) =>
        fact.In.IsMerged && fact.IsUniqueByFirst && Ordering.KeyOf(fact.Table) > 1 && fact.Table.Nesting == 0
        && (fact.Table.Combine == Combining.Sum || Ordering.KeyOf(fact.Table) == fact.Table.Columns.Count)
        && fact.Table.Columns.At(0) is { } first && first.Type.Form == TypeForm.Ref;

    /// <summary>How the table of a fact is made, if what rules make of it is not in order already.</summary>
    static FinishingWay WayOf(Ref<PlanFact> fact, Target target) =>
        fact.In.IsMerged && IsDirect(fact, target) ? FinishingWay.InPlace
        : IsOnlyScattered(fact, target) ? (fact.IsSortedByFirst ? FinishingWay.AsItIs : fact.IsCompleteByFirst ? FinishingWay.Scattered : FinishingWay.ScatteredSome)
        : fact.In.IsMerged && IsReducible(fact.Table) ? FinishingWay.ByPlace
        : IsAsGiven(fact) ? FinishingWay.AsItIs
        : fact.In.IsMerged && IsAboutRow(fact.Table) && fact.Table.Combine != Combining.Sum && fact.Table.Nesting == 0 ? FinishingWay.ByRow
        : fact.Table.Combine != Combining.Union ? FinishingWay.Sorted
        : fact.Table.Limit == 0 ? FinishingWay.SortedSet : FinishingWay.LimitedSet;

    // A value that has a place of its own is one word, which a card combines in one step. That of a fact that may have one value only is compared
    // leaf by leaf, so that two that differ are seen.
    static bool IsKeptAsWord(Ref<Declared> fact) => fact.Combine != Combining.Only;

    [Rule]
    static Facts<FactUse> Uses(Table<PlanFact> facts) =>
        from fact in facts.Rows
        where fact.Table.IsFact
        from target in fact.In.All.Rows
        select new FactUse(
            fact.In, fact.Table, target.Of, IsDirect(fact, target.Of), HasPlaces(fact, target.Of), fact.MakerCount == 1, fact.IsByRow, fact.FirstMaking ?? 0, fact.LastMaking is { } last ? last + 1 : 0, fact.LastGrowing ?? -1,
            fact.LastGrowing is not null && (fact.IsGrownNested ? fact.Table.Nesting > 0 : IsAboutRow(fact.Table)), fact.IsAskedFor, !(LeavesOutTables(target.Of) && IsDirect(fact, target.Of) && fact.IsByRow), WayOf(fact, target.Of), IsSortedByOne(fact), fact.IsOfPairs, IsKeptAsWord(fact.Table));
}

/// <summary>Finds where plans keep their facts.</summary>
[Pipeline(
    Inputs = [
        typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(ForTarget), typeof(KeptPlan), typeof(PlanStepPart), typeof(PlanCalls),
        typeof(PlanFact), typeof(PlanCover), typeof(PlanKnown), typeof(GrowsHere), typeof(byte)],
    Stages = [typeof(FindingOneWords), typeof(SolvedRows), typeof(FactKeeping), typeof(RuleCutting), typeof(Dissolving)],
    Outputs = [typeof(FactUse), typeof(RowOnce), typeof(RuleCut), typeof(NameGivenUp), typeof(KeptAcross), typeof(ComputedInPlace)])]
public static partial class FactPlacing;
