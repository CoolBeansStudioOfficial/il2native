using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What is known about the tables of facts from the rules alone. It is part of a plan, so that whoever divides it need not find it, and a rule
// library says it about its own facts. Only a fact that one rule or solution gives, outside of repeats, has something known about it here: that
// a repeat's facts only grow is said by the repeat.

/// <summary>That a relation gives each row of a table at most once, and which variable that row is.</summary>
[Fact(Combine.Any)] public readonly partial record struct RowsOnce(Ref<Node> Relation, Ref<Node> Row);

/// <summary>That it may leave some out, and that they may not come in their order.</summary>
[Fact(Combine.Any)] public readonly partial record struct LeavesRowsOut(Ref<Node> Relation);

[Fact(Combine.Any)] public readonly partial record struct MovesRows(Ref<Node> Relation);

/// <summary>That a relation gives each row of a group node, that is each group, at most once.</summary>
[Fact(Combine.Only)] public readonly partial record struct GroupsOnce(Ref<Node> Relation, Ref<Node> Group);

/// <summary>An order whose first key is the row itself, rising.</summary>
[Fact(Combine.Any)] public readonly partial record struct OrdersByRow(Ref<Node> Relation);

/// <summary>That a relation gives each pair of rows of two tables at most once, in the order of the first and then of the second, by a join.</summary>
[Fact(Combine.Any)] public readonly partial record struct PairsOnce(Ref<Node> Relation, Ref<Node> First, Ref<Node> Second, Ref<Node> Join);

/// <summary>The variable of a solution that goes through each row of a table once and in order, if there is one.</summary>
[Fact(Combine.Any)] public readonly partial record struct RowOnce(Ref<KeptPlan> In, Ref<Node> Solved, Ref<Node> Row);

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

    // A tree gives each row what it has, in the order of the table. Which rows are on a way is said once for each of them, however many ways lead over it.
    [Rule]
    static Facts<RowsOnce> Solved(Table<Inside> parts) =>
        from part in parts.Rows where Generalizing.IsTree(part.Of.Kind) && part.Role == Ordering.RoleOfRow(part.Of.Kind) select new RowsOnce(part.Of, part.Part);

    [Rule] static Facts<LeavesRowsOut> NotOnAWay(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Visit select new LeavesRowsOut(node);

    [Rule]
    static Facts<RowsOnce> Passed(Table<Node> nodes, Table<RowsOnce> known) =>
        from node in nodes.Rows where OnceSteps.IsStep(node.Kind) from input in node.First join one in known on input equals one.Relation select new RowsOnce(node, one.Row);

    [Rule] static Facts<GroupsOnce> Grouped(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Group select new GroupsOnce(node, node);

    [Rule]
    static Facts<GroupsOnce> PassedGroups(Table<Node> nodes, Table<GroupsOnce> known) =>
        from node in nodes.Rows where OnceSteps.IsStep(node.Kind) from input in node.First join one in known on input equals one.Relation select new GroupsOnce(node, one.Group);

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

[Repeat(BoundedBy = "how deep rules are")]
static class PassingPairs
{
    [Rule]
    static Facts<PairsOnce> Joined(Table<Node> nodes, Table<Inside> parts, Table<RowsOnce> rows) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Join
        from input in node.First
        where !input.MovesRows
        join one in rows on input equals one.Relation
        join part in parts.Rows on node equals part.Of
        where part.Role == 1 && part.Place == 0 && !part.Part.MovesRows
        join other in rows on part.Part equals other.Relation
        select new PairsOnce(node, one.Row, other.Row, node);

    [Rule]
    static Facts<PairsOnce> Passed(Table<Node> nodes, Table<PairsOnce> known) =>
        from node in nodes.Rows where OnceSteps.IsStep(node.Kind) && !OnceSteps.Orders(node.Kind) from input in node.First join one in known on input equals one.Relation select new PairsOnce(node, one.First, one.Second, one.Join);
}

/// <summary>Finds which rows each rule gives, and in what order.</summary>
[Stage(Reads = [typeof(Node), typeof(Inside)], Rules = [typeof(PassingOnce), typeof(ByRowOrders), typeof(MovingOnce), typeof(PassingPairs)])]
public static class OnceRows;

/// <summary>Finds which variable a solution goes through rows with.</summary>
[Stage(Reads = [typeof(Declared), typeof(Name), typeof(Node), typeof(Owner), typeof(PlanStepPart), typeof(PlanCover)])]
public static class SolvedRows
{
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
}

/// <summary>A rule, or a result of a solution, that gives a table its rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct TableGiver(Ref<Declared> Table, Ref<Node> Maker);

[Fact(Combine.Sum)] public readonly partial record struct GiverCount(Ref<Declared> Table, int Givers);

/// <summary>The one rule or result that gives a table, of which something can be known.</summary>
[Fact(Combine.Any)] public readonly partial record struct OneGiver(Ref<Declared> Table, Ref<Node> Maker);

/// <summary>A column of the rows that it gives, and the value there.</summary>
[Fact(Combine.Any)] public readonly partial record struct GivenColumn(Ref<Declared> Table, int Column, Ref<Node> Value);

/// <summary>That the rule gives each value of this column at most once.</summary>
[Fact(Combine.Any)] public readonly partial record struct OnceColumn(Ref<Declared> Table, int Column);

[Fact(Combine.Any)] public readonly partial record struct IsOnceInFirst(Ref<Declared> Table);

/// <summary>That a value is the same wherever the value of the first key column is.</summary>
[Fact(Combine.Any)] public readonly partial record struct ComesWith(Ref<Declared> Table, Ref<Node> Value);

[Fact(Combine.Sum)] public readonly partial record struct FollowingKeys(Ref<Declared> Table, int Count);

/// <summary>That the first two columns of a table are the pairs of a join, each once and in their order.</summary>
[Fact(Combine.Any)] public readonly partial record struct PairsGiven(Ref<Declared> Table);

/// <summary>That a solution gives a table's first column the rows that it goes through.</summary>
[Fact(Combine.Any)] public readonly partial record struct PassGives(Ref<Declared> Table);

/// <summary>How many key variables a group node has.</summary>
[Fact(Combine.Sum)] public readonly partial record struct GroupKeys(Ref<Node> Group, int Count);

/// <summary>How many of the first columns of a table are the key variables of the groups that its one rule gives rows for, each in its place.</summary>
[Fact(Combine.Sum)] public readonly partial record struct GroupColumns(Ref<Declared> Table, int Count);

/// <summary>That something is known about a table: of <paramref name="Count"/> columns from <paramref name="First"/> on.</summary>
[Fact(Combine.Any)] public readonly partial record struct KnownOf(Ref<Declared> Table, KnownKind Kind, int First, int Count);

[Stage(
    Reads = [
        typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(RowOnce), typeof(RowsOnce), typeof(LeavesRowsOut), typeof(MovesRows),
        typeof(PairsOnce), typeof(GroupsOnce)],
    Rules = [typeof(FollowingOn)])]
public static class Claiming
{
    [Rule]
    static Facts<TableGiver> Givers(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.Emit && part.Of.Kind is NodeKind.Rule or NodeKind.Result
        from table in part.Part.Declared
        select new TableGiver(table, part.Of);

    [Rule] static Facts<GiverCount> Counted(Table<TableGiver> all) => from one in all group one by one.Table into givers select new GiverCount(givers.Key, givers.Count());

    // A table that has unknown keys, or rows in the order of how deep they are, is left alone.
    [Rule]
    static Facts<OneGiver> Single(Table<TableGiver> all) =>
        from one in all where one.Table.GiverCount == 1 && one.Table.IsFact && one.Table.Nesting == 0 && one.Table.Limit == 0 && !one.Maker.Owner.In.IsRepeat select new OneGiver(one.Table, one.Maker);

    [Rule]
    static Facts<GivenColumn> Columns(Table<OneGiver> all, Table<Inside> parts) =>
        from one in all
        from output in one.Maker.Second
        join column in parts.Rows on output equals column.Of
        where column.Role == 0
        select new GivenColumn(one.Table, column.Place, column.Part);

    // Of a rule.

    [Rule]
    static Facts<OnceColumn> OfRules(Table<OneGiver> all, Table<GivenColumn> columns, Table<RowsOnce> rows) =>
        from one in all
        where one.Maker.Kind == NodeKind.Rule
        from relation in one.Maker.First
        join column in columns on one.Table equals column.Table
        join row in rows on new { Relation = relation, Row = column.Value } equals new { row.Relation, row.Row }
        select new OnceColumn(one.Table, column.Column);

    [Rule] static Facts<IsOnceInFirst> InFirst(Table<OnceColumn> all) => from one in all where one.Column == 0 select new IsOnceInFirst(one.Table);

    [Rule] static Facts<IsOnceInFirst> InPass(Table<PassGives> all) => from one in all select new IsOnceInFirst(one.Table);

    [Rule] static Facts<KnownOf> Once(Table<OnceColumn> all) => from one in all select new KnownOf(one.Table, KnownKind.AtMostOnce, one.Column, 1);

    [Rule]
    static Facts<KnownOf> InOrder(Table<OneGiver> all, Table<OnceColumn> columns) =>
        from one in all
        where one.Maker.Kind == NodeKind.Rule
        from relation in one.Maker.First
        where !relation.MovesRows
        join column in columns on one.Table equals column.Table
        select new KnownOf(one.Table, KnownKind.Sorted, column.Column, 1);

    // Rows that only differ in a value are combined, so only a column of the key stays whole.
    [Rule]
    static Facts<KnownOf> Whole(Table<OneGiver> all, Table<OnceColumn> columns) =>
        from one in all
        where one.Maker.Kind == NodeKind.Rule
        from relation in one.Maker.First
        where !relation.LeavesRowsOut
        join column in columns on one.Table equals column.Table
        where column.Column < Ordering.KeyOf(one.Table)
        select new KnownOf(one.Table, KnownKind.Complete, column.Column, 1);

    // Of a join that gives the rows of its two tables as the first two columns.

    [Rule]
    static Facts<PairsGiven> OfPairs(Table<OneGiver> all, Table<GivenColumn> columns, Table<GivenColumn> others, Table<PairsOnce> pairs) =>
        from one in all
        where one.Maker.Kind == NodeKind.Rule
        from relation in one.Maker.First
        join pair in pairs on relation equals pair.Relation
        join first in columns on one.Table equals first.Table
        where first.Column == 0 && first.Value == pair.First
        join second in others on one.Table equals second.Table
        where second.Column == 1 && second.Value == pair.Second
        select new PairsGiven(one.Table);

    [Rule] static Facts<KnownOf> PairsOnceEach(Table<PairsGiven> all) => from one in all select new KnownOf(one.Table, KnownKind.AtMostOnce, 0, 2);

    // Their order is not claimed. A processor meets the rows of both sides in order, but a card only those of the first, and gives the second in
    // order where it is asked to (see PairOrder.cs). Sorted is said only where every back end gives that order.

    // Of a group: a rule that has all its keys as the first columns, in their order, gives the table's rows each once. Groups come in the order of
    // their keys on every device, whatever the order of the rows that are grouped.

    [Rule] static Facts<GroupKeys> CountKeys(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.Group && part.Role == 1 group part by part.Of into keys select new GroupKeys(keys.Key, keys.Count());

    [Rule]
    static Facts<GroupColumns> OfGroupColumns(Table<OneGiver> all, Table<GivenColumn> columns, Table<Inside> parts, Table<GroupsOnce> groups) =>
        from one in all
        where one.Maker.Kind == NodeKind.Rule
        from relation in one.Maker.First
        join grouped in groups on relation equals grouped.Relation
        join column in columns on one.Table equals column.Table
        join part in parts.Rows on grouped.Group equals part.Of
        where part.Role == 1 && part.Place == column.Column && part.Part == column.Value
        group column by column.Table into found
        select new GroupColumns(found.Key, found.Count());

    [Rule]
    static Facts<KnownOf> GroupsOnceEach(Table<OneGiver> all, Table<GroupsOnce> groups) =>
        from one in all
        where one.Maker.Kind == NodeKind.Rule
        from relation in one.Maker.First
        join grouped in groups on relation equals grouped.Relation
        where grouped.Group.GroupKeys > 0 && one.Table.GroupColumns == grouped.Group.GroupKeys
        select new KnownOf(one.Table, KnownKind.AtMostOnce, 0, (int)grouped.Group.GroupKeys);

    [Rule]
    static Facts<KnownOf> GroupsInOrder(Table<OneGiver> all, Table<GroupsOnce> groups) =>
        from one in all
        where one.Maker.Kind == NodeKind.Rule
        from relation in one.Maker.First
        where !relation.MovesRows
        join grouped in groups on relation equals grouped.Relation
        where grouped.Group.GroupKeys > 0 && one.Table.GroupColumns == grouped.Group.GroupKeys
        select new KnownOf(one.Table, KnownKind.Sorted, 0, (int)grouped.Group.GroupKeys);

    // Of a solution: its result has the row that it goes through, and goes through each once and in order.

    [Rule]
    static Facts<PassGives> OfSolutions(Table<OneGiver> all, Table<GivenColumn> columns, Table<RowOnce> rows) =>
        from one in all
        where one.Maker.Kind == NodeKind.Result
        join column in columns on one.Table equals column.Table
        where column.Column == 0
        join row in rows on new { Solved = one.Maker.Owner.Root, Row = column.Value } equals new { row.Solved, row.Row }
        select new PassGives(one.Table);

    [Rule] static Facts<KnownOf> PassOnce(Table<PassGives> all) => from one in all select new KnownOf(one.Table, KnownKind.AtMostOnce, 0, 1);

    [Rule] static Facts<KnownOf> PassInOrder(Table<PassGives> all) => from one in all select new KnownOf(one.Table, KnownKind.Sorted, 0, 1);

    // Key columns that follow from the first one, as the block of a definition does from the definition. Then rows with the same first column
    // are the same row of the table, though the rules may give it often.

    [Rule] static Facts<ComesWith> Itself(Table<GivenColumn> columns) => from column in columns where column.Column == 0 select new ComesWith(column.Table, column.Value);

    [Rule]
    static Facts<FollowingKeys> Following(Table<GivenColumn> columns, Table<ComesWith> follows) =>
        from column in columns
        where column.Column > 0 && column.Column < Ordering.KeyOf(column.Table)
        join one in follows on new { column.Table, column.Value } equals new { one.Table, one.Value }
        group column by column.Table into found
        select new FollowingKeys(found.Key, found.Count());

    [Rule]
    static Facts<KnownOf> Decided(Table<OneGiver> all) =>
        from one in all
        where !one.Table.IsOnceInFirst && Ordering.KeyOf(one.Table) > 1 && one.Table.FollowingKeys == Ordering.KeyOf(one.Table) - 1
        select new KnownOf(one.Table, KnownKind.Unique, 0, 1);
}

[Repeat(BoundedBy = "how deep values are")]
static class FollowingOn
{
    [Rule]
    static Facts<ComesWith> Read(Table<Node> nodes, Table<ComesWith> follows) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.ColumnOf
        from row in node.First
        join one in follows on row equals one.Value
        select new ComesWith(one.Table, node);

    // A solution names what it computes once.

    [Rule]
    static Facts<ComesWith> Named(Table<Node> nodes, Table<ComesWith> follows) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Named
        from value in node.Second
        join one in follows on value equals one.Value
        from variable in node.First
        select new ComesWith(one.Table, variable);

    [Rule]
    static Facts<ComesWith> Naming(Table<Node> nodes, Table<ComesWith> follows) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Named
        from variable in node.First
        join one in follows on variable equals one.Value
        from value in node.Second
        select new ComesWith(one.Table, value);
}

/// <summary>Finds what is known about the tables of a plan.</summary>
[Pipeline(
    Inputs = [
        typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(ForTarget), typeof(KeptPlan), typeof(PlanStepPart), typeof(PlanCover),
        typeof(byte)],
    Stages = [typeof(OnceRows), typeof(SolvedRows), typeof(Claiming)],
    Outputs = [typeof(KnownOf)])]
public static partial class KnownFinding;
