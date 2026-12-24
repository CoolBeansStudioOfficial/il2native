namespace Canopy.Compiler.Rules;

// What the parts of rules that join tables are for the one who puts their steps in order: which relations are steps after some rows, which of
// these go over rows, which variables rows give, and which rows have an order of their own inside.

/// <summary>A variable somewhere inside a node, or the node itself if it is one.</summary>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct HoldsVariable(Ref<Node> Node, Ref<Node> Variable);

/// <summary>A variable that rows have. Rows that were only asked about give none.</summary>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct OffersVariable(Ref<Node> Rows, Ref<Node> Variable);

/// <summary>A relation that is a step after the rows of its first part, and whether it goes over rows of its own.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsRowStep(Ref<Node> Relation, bool GoesOver);

/// <summary>Rows that need all of the rows of their input, which have an order of their own therefore.</summary>
[Fact(Combine.Any)] public readonly partial record struct OrdersInside(Ref<Node> Relation);

[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(byte)],
    Stages = [typeof(Offering)],
    Outputs = [typeof(OffersVariable), typeof(IsRowStep), typeof(OrdersInside)])]
public static partial class Offers;

[Stage(Reads = [typeof(Node), typeof(Inside)], Rules = [typeof(HoldingVariables), typeof(OfferingRows)])]
public static class Offering
{
    internal static bool IsStep(NodeKind kind) => kind is NodeKind.Filter or NodeKind.Let or NodeKind.Present or NodeKind.Expand or NodeKind.Members or NodeKind.Join or NodeKind.Fewer;

    /// <summary>Whether rows of a kind give what their input gives, and at most what they add.</summary>
    internal static bool GivesInput(NodeKind kind) => IsStep(kind) || kind == NodeKind.Exists;

    /// <summary>Which part of a kind of rows is a variable that they add, or -1.</summary>
    internal static int Added(NodeKind kind) => kind switch { NodeKind.Let => 1, NodeKind.Present or NodeKind.Expand or NodeKind.Members => 2, _ => -1 };

    [Rule]
    static Facts<IsRowStep> Steps(Table<Node> nodes) =>
        from node in nodes.Rows where IsStep(node.Kind) select new IsRowStep(node, node.Kind == NodeKind.Join || node.Kind == NodeKind.Expand || node.Kind == NodeKind.Members);

    [Rule]
    static Facts<OrdersInside> Inner(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Group || node.Kind == NodeKind.Number || node.Kind == NodeKind.RunningTotal select new OrdersInside(node);
}

[Repeat(BoundedBy = "how deep rules are")]
static class HoldingVariables
{
    [Rule] static Facts<HoldsVariable> Itself(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Local select new HoldsVariable(node, node);

    [Rule]
    static Facts<HoldsVariable> Around(Table<HoldsVariable> all, Table<Inside> parts) =>
        from one in all join part in parts on one.Node equals part.Part select new HoldsVariable(part.Of, one.Variable);
}

[Repeat(BoundedBy = "how long a chain of relations is")]
static class OfferingRows
{
    [Rule]
    static Facts<OffersVariable> All(Table<HoldsVariable> all) =>
        from one in all where Ordering.IsRelation(one.Node.Kind) && !Offering.GivesInput(one.Node.Kind) select new OffersVariable(one.Node, one.Variable);

    [Rule]
    static Facts<OffersVariable> OfInput(Table<OffersVariable> all, Table<Inside> parts) =>
        from one in all
        join part in parts on one.Rows equals part.Part
        where Offering.GivesInput(part.Of.Kind) && (part.Role == 0 || part.Of.Kind == NodeKind.Join && part.Role == 1)
        select new OffersVariable(part.Of, one.Variable);

    [Rule]
    static Facts<OffersVariable> Own(Table<Inside> parts) =>
        from part in parts.Rows where part.Role == Offering.Added(part.Of.Kind) select new OffersVariable(part.Of, part.Part);
}
