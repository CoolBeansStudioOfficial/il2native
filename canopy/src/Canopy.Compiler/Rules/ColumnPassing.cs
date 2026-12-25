using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Which columns a step over states can be carried through. Where a fact has one value for a key, and whoever makes it gives a variable of a
// state for it, the readers of the column can take that variable's place, so that states that they do not tell apart are one. That holds only if
// every reader reads columns of rows that it goes over: one that asks for the row of a key, or a tree or a graph that is gone along the fact,
// reads it as it is stored.

/// <summary>A column of a fact whose readers can take the place of the variable that it stores.</summary>
[Fact(Combine.Any)] public readonly partial record struct MayPass(Ref<Declared> Fact, Ref<Name> Column);

/// <summary>A fact that some step asks for the row of a key.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsLookedUp(Ref<Declared> Fact);

/// <summary>A node that is in the rows that something is climbed along.</summary>
[Fact(Combine.Any)] public readonly partial record struct InClimb(Ref<Node> Node);

/// <summary>A fact that something is climbed along.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsClimbedOver(Ref<Declared> Fact);

[Repeat(BoundedBy = "how deep relations are")]
static class Climbs
{
    [Rule]
    static Facts<InClimb> Rows(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.Climbed && part.Role == 0 select new InClimb(part.Part);

    [Rule]
    static Facts<InClimb> Parts(Table<InClimb> all, Table<Inside> parts) => from one in all join part in parts on one.Node equals part.Of select new InClimb(part.Part);
}

/// <summary>A fact that the pipeline gives out, which is stored whatever its readers do.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsStoredAnyway(Ref<Declared> Fact);

static class ColumnsToPass
{
    [Rule] static Facts<IsStoredAnyway> Given(Table<GivenOut> given) => from one in given.Rows select new IsStoredAnyway(one.Fact);

    [Rule] static Facts<IsLookedUp> Asked(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.FactOf from fact in node.Declared select new IsLookedUp(fact);

    [Rule]
    static Facts<IsClimbedOver> Over(Table<InClimb> all) =>
        from one in all where one.Node.Kind == NodeKind.Scan || one.Node.Kind == NodeKind.ColumnOf from fact in one.Node.Declared select new IsClimbedOver(fact);

    // A column of a key is part of what a row is, and a column that several rows add up to or compete for is no row's own.
    [Rule]
    static Facts<MayPass> Passable(Table<Declared> facts) =>
        from fact in facts.Rows
        where fact.IsFact && (fact.Combine == Combining.Only || fact.Combine == Combining.Any) && !fact.IsLookedUp && !fact.IsClimbedOver && !fact.IsStoredAnyway
        from column in fact.Columns.Part(fact.Keys, fact.Columns.Count - fact.Keys).Rows
        select new MayPass(fact, column.Name);
}

[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(byte), typeof(GivenOut)],
    Stages = [typeof(PassingColumns)],
    Outputs = [typeof(MayPass)])]
public static partial class ColumnPassing;

[Stage(Reads = [typeof(Node), typeof(Inside), typeof(Declared), typeof(Field), typeof(Name), typeof(GivenOut)], Rules = [typeof(Climbs), typeof(ColumnsToPass)])]
public static class PassingColumns;
