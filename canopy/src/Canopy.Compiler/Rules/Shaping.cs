using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What can be said of the relations of a rule before anyone knows on what they run: which variables they have and which are needed, and which
// steps follow each other. These facts are about nodes of the plan, so they are there once for all back ends.

/// <summary>The steps that lead to the rows of a relation, itself included, back to what is not one.</summary>
[Fact(Combine.Union)] public readonly partial record struct RouteOf(Ref<Node> Relation, Ref<Node> Step);

/// <summary>What that is: rows that are stored, or those of a table.</summary>
[Fact(Combine.Only)] public readonly partial record struct RouteFrom(Ref<Node> Relation, Ref<Node> From);

/// <summary>The last step of its route that goes over others.</summary>
[Fact(Combine.Max)] public readonly partial record struct LastOver(Ref<Node> Relation, Ref<Node> Step);

/// <summary>That a route has a step that leaves out rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct LeavesOut(Ref<Node> Relation);

[Stage(
    Reads = [typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name)],
    Rules = [typeof(Following), typeof(HandingDown)])]
public static class Shaping
{
    internal static bool IsRelation(NodeKind kind) => kind is >= NodeKind.Unit and <= NodeKind.Visit;

    /// <summary>Whether a relation does something with the rows of another one, one by one.</summary>
    internal static bool IsStep(NodeKind kind) =>
        kind is NodeKind.Filter or NodeKind.Let or NodeKind.Present or NodeKind.Expand or NodeKind.Members or NodeKind.Join or NodeKind.Exists or NodeKind.Fewer;

    internal static bool GoesOver(NodeKind kind) => kind is NodeKind.Expand or NodeKind.Members or NodeKind.Join;

    internal static bool Tests(NodeKind kind) => kind is NodeKind.Filter or NodeKind.Present or NodeKind.Exists or NodeKind.Fewer;

    internal static Ref<Node>? RouteOrNone(Ref<Node> relation) => IsStep(relation.Kind) ? relation : null;

    internal static bool IsAfter(Ref<Node> step, Ref<Node>? other) => other is not { } known || step.Number > known.Number;

    [Rule] static Facts<LastOver> Last(Table<Node> nodes) => from node in nodes.Rows from step in node.RouteOf where GoesOver(step.Kind) select new LastOver(node, step);

    [Rule] static Facts<LeavesOut> Leaving(Table<Node> nodes) => from node in nodes.Rows from step in node.RouteOf where Tests(step.Kind) select new LeavesOut(node);

    // Variables that are asked for by whatever is given the rows.

    [Rule]
    static Facts<NeededAfter> ByOutput(Table<Owner> owners) =>
        from owner in owners.Rows
        where owner.Kind == OwnerKind.Rule
        from output in owner.Root.Second
        from relation in owner.Root.First
        from variable in output.UsesVariable
        select new NeededAfter(relation, variable);

    [Rule]
    static Facts<NeededAfter> ByRelation(Table<Inside> inputs, Table<Inside> parts) =>
        from input in inputs.Rows
        where IsRelation(input.Of.Kind) && IsRelation(input.Part.Kind)
        join part in parts.Rows on input.Of equals part.Of
        where !IsRelation(part.Part.Kind)
        from variable in part.Part.UsesVariable
        select new NeededAfter(input.Part, variable);
}

[Repeat(BoundedBy = "how deep rules are")]
static class Following
{
    [Rule] static Facts<RouteOf> OwnStep(Table<Node> nodes) => from node in nodes.Rows where Shaping.IsStep(node.Kind) select new RouteOf(node, node);

    [Rule]
    static Facts<RouteOf> StepsBefore(Table<Node> nodes) =>
        from node in nodes.Rows where Shaping.IsStep(node.Kind) from input in node.First from step in input.RouteOf select new RouteOf(node, step);

    [Rule] static Facts<RouteFrom> FromItself(Table<Node> nodes) => from node in nodes.Rows where Shaping.IsRelation(node.Kind) && !Shaping.IsStep(node.Kind) select new RouteFrom(node, node);

    [Rule]
    static Facts<RouteFrom> FromInput(Table<Node> nodes) =>
        from node in nodes.Rows where Shaping.IsStep(node.Kind) from input in node.First from first in input.RouteFrom select new RouteFrom(node, first);

    // Variables.

    [Rule] static Facts<UsesVariable> Itself(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Local select new UsesVariable(node, node);

    [Rule]
    static Facts<UsesVariable> ByParts(Table<Inside> parts) =>
        from part in parts.Rows where !Shaping.IsRelation(part.Of.Kind) && !Shaping.IsRelation(part.Part.Kind) from variable in part.Part.UsesVariable select new UsesVariable(part.Of, variable);

    /// <summary>The part of a relation that is the variable it gives each row, or -1.</summary>
    static int RoleOfVariable(NodeKind kind) => kind switch { NodeKind.Scan => 0, NodeKind.Let => 1, NodeKind.Present or NodeKind.Expand or NodeKind.Members => 2, _ => -1 };

    [Rule] static Facts<Has> OwnVariable(Table<Inside> parts) => from part in parts.Rows where part.Role == RoleOfVariable(part.Of.Kind) select new Has(part.Of, part.Part);

    // A tree has its rows and what it gives each of them.
    [Rule]
    static Facts<Has> OfTree(Table<Inside> parts) =>
        from part in parts.Rows
        where Climbing.IsSolved(part.Of.Kind) && (part.Role == Ordering.RoleOfRow(part.Of.Kind) || Climbing.ValueAt(part.Of.Kind, part.Role) >= 0)
        select new Has(part.Of, part.Part);

    // A join has the variables of both sides.
    [Rule]
    static Facts<Has> OfInput(Table<Inside> parts) =>
        from part in parts.Rows where (Shaping.IsStep(part.Of.Kind) || part.Of.Kind == NodeKind.SolveSequence) && (part.Role == 0 || (part.Role == 1 && part.Of.Kind == NodeKind.Join)) from variable in part.Part.Has select new Has(part.Of, variable);
}

[Repeat(BoundedBy = "how deep rules are")]
static class HandingDown
{
    // A group gives nothing on of what it is made of.
    [Rule]
    static Facts<NeededAfter> HandedOn(Table<Inside> parts) =>
        from part in parts.Rows
        where Shaping.IsRelation(part.Of.Kind) && Shaping.IsRelation(part.Part.Kind) && part.Of.Kind != NodeKind.Group
        from variable in part.Of.NeededAfter
        select new NeededAfter(part.Part, variable);
}
