using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What is done for each row of a solution on the CPU, and whether it is quick. Every row does the same: what a rule decides is data in what is
// carried and in what is given, and no condition is asked ahead of the rest to leave rows out.

/// <summary>What a name in a solution stands for.</summary>
[Fact(Combine.Only)] public readonly partial record struct DefinedAs(Ref<Node> Variable, Ref<Node> Value);

/// <summary>What the CPU does with something of a solution for every row, in this order.</summary>
/// <param name="Place">Its place among them.</param>
[Fact(Combine.Any)] public readonly partial record struct AlongStep(Ref<Node> Solved, int Place, Ref<Node> Node);

/// <summary>The name of a row function that the processor's kernels compute in place, as <see cref="Dissolving"/> says.</summary>
[Table] public readonly partial record struct InPlace(Ref<Name> Function);

[Fact(Combine.Any)] public readonly partial record struct IsInPlace(Ref<Name> Function);

/// <summary>That an expression is not made only of what a row itself has, and of what is quick to do with it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSlow(Ref<Node> Node);

/// <summary>The partitions in which some of what is done for a row of a solution is not quick.</summary>
[Fact(Combine.Union)] public readonly partial record struct HasSlowPart(Ref<Node> Solved, Ref<Partition> In);

/// <summary>
/// That all that is done for a row is quick, and only with numbers that the row itself has, and that all results go after those of the row before it, or that every row has one. Then a result is
/// stored for each row, and the next one over it if it does not count, which leaves nothing for the processor to guess: of 10 million rows of which every second one counts, a branch took 32 ms on
/// one core of a Ryzen 7 7800X3D. Where the numbers allow it, all is done for several rows at once.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct IsSmoothAlong(Ref<Partition> In, Ref<Node> Solved);

/// <summary>Finds what is done along the rows of a solution, and whether all of it is quick.</summary>
[Stage(
    Reads = [typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(InPlace), typeof(Partition), typeof(DividedRule), typeof(ResultAlong), typeof(TypeColumn), typeof(IsTabled), typeof(byte)],
    Rules = [typeof(Slowing)])]
public static class AlongRows
{
    [Rule] static Facts<DefinedAs> Defined(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Named from variable in node.First from value in node.Second select new DefinedAs(variable, value);

    internal static bool IsDone(NodeKind kind) => kind is NodeKind.CarriedTotal or NodeKind.CarriedState or NodeKind.Result;

    [Rule]
    static Facts<AlongStep> Things(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Solved && IsDone(part.Part.Kind)
        select new AlongStep(part.Of, (part.Part.Kind == NodeKind.Result ? 1 << 20 : 0) + part.Place, part.Part);

    // Whether it is quick.

    [Rule] static Facts<IsInPlace> InPlaces(Table<InPlace> all) => from one in all.Rows select new IsInPlace(one.Function);

    [Rule] static Facts<HasSlowPart> ByCarrying(Table<DividedRule> rules, Table<Inside> parts) =>
        from one in rules join part in parts.Rows on one.Rule.Root equals part.Of where part.Part.Kind is NodeKind.CarriedTotal or NodeKind.CarriedState && !part.Part.IsTabled select new HasSlowPart(part.Of, one.In);

    [Rule]
    static Facts<HasSlowPart> ByResult(Table<ResultAlong> results) =>
        from one in results
        where one.Goes is not (Landing.Next or Landing.Every) || (one.Result.First is { } condition && condition.IsSlow)
        select new HasSlowPart(one.Result.Owner.Root, one.In);

    [Rule]
    static Facts<HasSlowPart> ByColumn(Table<ResultAlong> results, Table<Inside> columns) =>
        from one in results from output in one.Result.Second join column in columns.Rows on output equals column.Of where column.Part.IsSlow select new HasSlowPart(one.Result.Owner.Root, one.In);

    [Rule]
    static Facts<IsSmoothAlong> Smooth(Table<DividedRule> rules) =>
        from one in rules
        where one.Rule.Root.Kind == NodeKind.Solved
        from rows in one.Rule.Root.First
        where rows.Kind == NodeKind.Scan && !one.Rule.Root.HasSlowPart.Contains(one.In)
        select new IsSmoothAlong(one.In, one.Rule.Root);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Slowing
{
    static bool IsQuick(NodeKind kind) =>
        kind is NodeKind.Local or NodeKind.ColumnOf or NodeKind.Const or NodeKind.Unary or NodeKind.Binary or NodeKind.Convert or NodeKind.Choose or NodeKind.HasValue or NodeKind.ValueOf or NodeKind.Some or NodeKind.None
            or NodeKind.Make or NodeKind.FieldOf;

    /// <summary>The row that a solution is at, if it goes over a table.</summary>
    static Ref<Node>? RowOf(Ref<Node> node) => node.Owner.Root.First is { } rows && rows.Kind == NodeKind.Scan ? rows.First : null;

    [Rule]
    static Facts<IsSlow> Itself(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Owner.Kind == OwnerKind.Solution && Ordering.IsExpression(node.Kind)
            && (!(IsQuick(node.Kind) || node.Kind == NodeKind.FactOf || (node.Kind == NodeKind.Call && node.Name is { } function && function.IsInPlace)) || (node.Kind is NodeKind.ColumnOf or NodeKind.FactOf && node.First != RowOf(node))
                || (node.Kind == NodeKind.Local && node.DefinedAs is null && (Ref<Node>?)node != RowOf(node) && !node.IsTabled))
        select new IsSlow(node);

    [Rule] static Facts<IsSlow> ByPart(Table<IsSlow> all, Table<Inside> parts) => from one in all join part in parts.Rows on one.Node equals part.Part where Ordering.IsExpression(part.Of.Kind) select new IsSlow(part.Of);

    [Rule] static Facts<IsSlow> ByName(Table<IsSlow> all, Table<DefinedAs> names) => from one in all join name in names on one.Node equals name.Value select new IsSlow(name.Variable);
}
