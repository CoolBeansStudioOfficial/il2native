using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Before anything is shortened: which steps are of use at all, and how much of each rule clauses can say.

/// <summary>A table that a step has to do with in any way but making it.</summary>
[Fact(Combine.Any)] public readonly partial record struct StepMentions(Ref<Declared> Table, Ref<Equation> Step);

/// <summary>That a step has to do with what another one makes.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSuppliedBy(Ref<Equation> Step, Ref<Equation> Maker);

/// <summary>That something in the end needs a step.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOfUse(Ref<Equation> Step);

/// <summary>That a step is a repeat which finds that something is so of rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct GrowsFlag(Ref<Equation> Step);

/// <summary>That something said of what such repeats find can depend on a step, or be needed for it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsTalkedOf(Ref<Equation> Step);

/// <summary>That a rule does more than bring rows together and look at them.</summary>
[Fact(Combine.Any)] public readonly partial record struct SaysMore(Ref<Owner> Rule);

[Fact(Combine.Only)] public readonly partial record struct SaidAs(Ref<Owner> Rule, SayingKind Kind);

/// <summary>That a variable for rows is used for more than their columns.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUsedItself(Ref<Node> Variable);

/// <summary>That going over the rows of a fact is going over the rows that it is about, because it only says that something is so of them.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOverRows(Ref<Node> Scan);

[Fact(Combine.Sum)] public readonly partial record struct GivenFacts(Ref<Equation> Step, int Number);

/// <summary>That a repeat finds one thing alone, which is so of rows of a table.</summary>
[Fact(Combine.Any)] public readonly partial record struct SpreadsAlone(Ref<Declared> Table, Ref<Equation> Repeat);

/// <summary>That a repeat finds one thing of rows for which a rule finds the groups.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSpreadInGroups(Ref<Owner> Groups, Ref<Equation> Repeat);

/// <summary>What an item of a clause says, of a rule that is said as clauses but not as it stands.</summary>
public enum ItemForm
{
    /// <summary>The rows of the tree.</summary>
    TreeRow,

    /// <summary>That the rule's step gives what is so of a row.</summary>
    TreeBecomes,

    /// <summary>That a row has a parent, and that the fact is so of it.</summary>
    HasParent, ParentFact,

    /// <summary>The links of a graph, and that they have both ends.</summary>
    LinkRow, HasFrom, HasTo,

    /// <summary>That what spreads is so of the group of the end that gives it, and that the ends are in different groups, each way round.</summary>
    GiverFact, Differ, DifferBack,
}

/// <summary>An item of a clause of such a rule. A tree has one for the start and one for what a parent gives, groups have one each way.</summary>
[Fact(Combine.Any)] public readonly partial record struct SaidItem(Ref<Owner> Rule, ClauseKind Clause, int Place, ItemForm Form);

[Stage(
    Reads = [
        typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Equation), typeof(HeldByStep), typeof(GivenOut), typeof(StepLooks),
        typeof(StepGives), typeof(NamedIn)],
    Rules = [typeof(BeingOfUse), typeof(TalkingOf)])]
public static class Sayings
{
    [Rule] static Facts<StepMentions> Looks(Table<StepLooks> all) => from one in all select new StepMentions(one.Table, one.Step);

    [Rule] static Facts<StepMentions> Names(Table<HeldByStep> parts, Table<NamedIn> named) => from part in parts join one in named on part.Owner equals one.Owner select new StepMentions(one.Table, part.Step);

    [Rule]
    static Facts<IsSuppliedBy> Supplies(Table<StepMentions> all, Table<StepGives> given) =>
        from one in all join other in given on one.Table equals other.Fact where one.Step != other.Step select new IsSuppliedBy(one.Step, other.Step);

    /// <summary>Whether a fact only says that something is so of a row, as soon as one rule says it.</summary>
    static bool IsFlag(Ref<Declared> fact) => fact.IsFact && fact.Combine == Combining.Any && Bypassing.IsFlag(fact);

    [Rule] static Facts<GrowsFlag> Grown(Table<HeldByStep> parts, Table<StepGives> given) => from part in parts where part.Owner.In.IsRepeat join one in given on part.Step equals one.Step where IsFlag(one.Fact) select new GrowsFlag(part.Step);

    // How much clauses say.

    static bool BringsTogether(NodeKind kind) => kind is NodeKind.Unit or NodeKind.Scan or NodeKind.Filter or NodeKind.Let or NodeKind.Present or NodeKind.Join or NodeKind.Exists or NodeKind.Expand;

    [Rule] static Facts<SaysMore> More(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.WriteBytes || (Ordering.IsRelation(node.Kind) && !BringsTogether(node.Kind)) select new SaysMore(node.Owner);

    [Rule] static Facts<SaidAs> Wholly(Table<HeldByStep> parts) => from part in parts where part.Step.IsTalkedOf && !part.Owner.SaysMore select new SaidAs(part.Owner, SayingKind.Whole);

    // The roles of what trees and groups have.
    const int RowOfTree = 4, AfterOfTree = 6, RowOfGroup = 3, FirstOfGroup = 4;

    static bool IsBool(Ref<Node> node) => node.Type is { } type && type.Form == TypeForm.Primitive && type.Primitive == Primitive.Bool;

    [Rule]
    static Facts<SaidAs> Trees(Table<HeldByStep> parts, Table<Inside> rows, Table<Inside> afters, Table<Inside> columns) =>
        from part in parts
        where part.Step.IsTalkedOf && !part.Owner.In.IsRepeat
        from filter in part.Owner.Root.First
        where filter.Kind == NodeKind.Filter
        from tree in filter.First
        where tree.Kind == NodeKind.SolveDown
        from condition in filter.Second
        where IsBool(condition)
        from output in part.Owner.Root.Second
        where output.Kind == NodeKind.Emit
        from fact in output.Declared
        where IsFlag(fact)
        join after in afters.Rows on new { Of = tree, Role = AfterOfTree, Part = condition } equals new { after.Of, after.Role, after.Part }
        join row in rows.Rows on new { Of = tree, Role = RowOfTree } equals new { row.Of, row.Role }
        join column in columns.Rows on new { Of = output, row.Part } equals new { column.Of, column.Part }
        select new SaidAs(part.Owner, SayingKind.Tree);

    [Rule]
    static Facts<SaidAs> Groups(Table<HeldByStep> parts, Table<Inside> rows, Table<Inside> firsts, Table<Inside> members, Table<Inside> groups) =>
        from part in parts
        where part.Step.IsTalkedOf
        from collapse in part.Owner.Root.First
        where collapse.Kind == NodeKind.Collapse
        from output in part.Owner.Root.Second
        where output.Kind == NodeKind.Emit
        from fact in output.Declared
        where fact.Columns.Count == 2
        join row in rows.Rows on new { Of = collapse, Role = RowOfGroup } equals new { row.Of, row.Role }
        join first in firsts.Rows on new { Of = collapse, Role = FirstOfGroup } equals new { first.Of, first.Role }
        join member in members.Rows on new { Of = output, Place = 0, row.Part } equals new { member.Of, member.Place, member.Part }
        join of in groups.Rows on new { Of = output, Place = 1, first.Part } equals new { of.Of, of.Place, of.Part }
        select new SaidAs(part.Owner, SayingKind.Groups);

    // What clauses of trees and groups are made of.

    [Rule] static Facts<SaidItem> TreeRow(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Tree select new SaidItem(one.Rule, ClauseKind.Start, 0, ItemForm.TreeRow);
    [Rule] static Facts<SaidItem> TreeBecomes(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Tree select new SaidItem(one.Rule, ClauseKind.Start, 1, ItemForm.TreeBecomes);
    [Rule] static Facts<SaidItem> NextRow(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Tree select new SaidItem(one.Rule, ClauseKind.Next, 0, ItemForm.TreeRow);
    [Rule] static Facts<SaidItem> NextBecomes(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Tree select new SaidItem(one.Rule, ClauseKind.Next, 1, ItemForm.TreeBecomes);
    [Rule] static Facts<SaidItem> NextHasParent(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Tree select new SaidItem(one.Rule, ClauseKind.Next, 2, ItemForm.HasParent);
    [Rule] static Facts<SaidItem> NextParent(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Tree select new SaidItem(one.Rule, ClauseKind.Next, 3, ItemForm.ParentFact);
    [Rule] static Facts<SaidItem> AlongLinkRow(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Along, 0, ItemForm.LinkRow);
    [Rule] static Facts<SaidItem> AlongHasFrom(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Along, 1, ItemForm.HasFrom);
    [Rule] static Facts<SaidItem> AlongHasTo(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Along, 2, ItemForm.HasTo);
    [Rule] static Facts<SaidItem> AlongGiverFact(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Along, 3, ItemForm.GiverFact);
    [Rule] static Facts<SaidItem> AlongDiffer(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Along, 4, ItemForm.Differ);
    [Rule] static Facts<SaidItem> AlongDifferBack(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Along, 5, ItemForm.DifferBack);
    [Rule] static Facts<SaidItem> BackLinkRow(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Back, 0, ItemForm.LinkRow);
    [Rule] static Facts<SaidItem> BackHasFrom(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Back, 1, ItemForm.HasFrom);
    [Rule] static Facts<SaidItem> BackHasTo(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Back, 2, ItemForm.HasTo);
    [Rule] static Facts<SaidItem> BackGiverFact(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Back, 3, ItemForm.GiverFact);
    [Rule] static Facts<SaidItem> BackDiffer(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Back, 4, ItemForm.Differ);
    [Rule] static Facts<SaidItem> BackDifferBack(Table<SaidAs> all) => from one in all where one.Kind == SayingKind.Groups select new SaidItem(one.Rule, ClauseKind.Back, 5, ItemForm.DifferBack);

    [Rule] static Facts<GivenFacts> Count(Table<StepGives> all) => from one in all group one by one.Step into facts select new GivenFacts(facts.Key, facts.Count());

    [Rule]
    static Facts<SpreadsAlone> Alone(Table<StepGives> given) =>
        from one in given where one.Step.GrowsFlag && one.Step.GivenFacts == 1 from about in one.Fact.Columns.At(0) from table in about.Type.Declared select new SpreadsAlone(table, one.Step);

    [Rule]
    static Facts<IsSpreadInGroups> Spreads(Table<SaidAs> all, Table<Inside> rows, Table<SpreadsAlone> spreads) =>
        from one in all
        where one.Kind == SayingKind.Groups
        from collapse in one.Rule.Root.First
        join row in rows.Rows on new { Of = collapse, Role = RowOfGroup } equals new { row.Of, row.Role }
        from type in row.Part.Type
        from table in type.Declared
        join spread in spreads on table equals spread.Table
        select new IsSpreadInGroups(one.Rule, spread.Repeat);

    [Rule] static Facts<IsUsedItself> Itself(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind is not (NodeKind.ColumnOf or NodeKind.Scan) select new IsUsedItself(part.Part);

    [Rule]
    static Facts<IsOverRows> OverRows(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Scan from fact in node.Declared where IsFlag(fact) from row in node.First where !row.IsUsedItself select new IsOverRows(node);
}

[Repeat(BoundedBy = "how many steps need each other in a row")]
static class BeingOfUse
{
    [Rule] static Facts<IsOfUse> GivesOut(Table<GivenOut> all, Table<StepGives> given) => from one in all join fact in given on one.Fact equals fact.Fact select new IsOfUse(fact.Step);

    [Rule]
    static Facts<IsOfUse> Writes(Table<HeldByStep> parts, Table<Node> nodes) =>
        from part in parts join node in nodes.Rows on part.Owner equals node.Owner where node.Kind == NodeKind.WriteBytes select new IsOfUse(part.Step);

    [Rule] static Facts<IsOfUse> Before(Table<IsSuppliedBy> all) => from one in all where one.Step.IsOfUse select new IsOfUse(one.Maker);
}

[Repeat(BoundedBy = "how many steps need each other in a row")]
static class TalkingOf
{
    [Rule] static Facts<IsTalkedOf> Repeats(Table<GrowsFlag> all) => from one in all where one.Step.IsOfUse select new IsTalkedOf(one.Step);

    [Rule]
    static Facts<IsTalkedOf> Readers(Table<HeldByStep> parts, Table<IsSuppliedBy> supplies) =>
        from part in parts where !part.Owner.In.IsRepeat && part.Step.IsOfUse join one in supplies on part.Step equals one.Step where one.Maker.GrowsFlag select new IsTalkedOf(part.Step);

    [Rule] static Facts<IsTalkedOf> Makers(Table<IsSuppliedBy> all) => from one in all where one.Step.IsTalkedOf select new IsTalkedOf(one.Maker);
}

/// <summary>Finds which steps are of use, and what can be said of them.</summary>
[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(Equation), typeof(HeldByStep), typeof(GivenOut), typeof(byte)],
    Stages = [typeof(StepUsing), typeof(Sayings)],
    Outputs = [typeof(IsOfUse), typeof(IsTalkedOf), typeof(StepMentions), typeof(SaidAs), typeof(IsOverRows), typeof(IsSpreadInGroups), typeof(SaidItem)])]
public static partial class SayingFinding;
