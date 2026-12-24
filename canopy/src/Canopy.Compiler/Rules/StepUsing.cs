using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>A rule or a solution that a step of a pipeline has.</summary>
[Table] public readonly partial record struct HeldByStep(Ref<Owner> Owner, Ref<Equation> Step);

/// <summary>A fact that a pipeline gives out.</summary>
[Table] public readonly partial record struct GivenOut(Ref<Declared> Fact);

/// <summary>A table whose rows a step looks at.</summary>
[Fact(Combine.Any)] public readonly partial record struct StepLooks(Ref<Declared> Table, Ref<Equation> Step);

[Fact(Combine.Any)] public readonly partial record struct StepGives(Ref<Declared> Fact, Ref<Equation> Step);

/// <summary>That a step reads what another one makes.</summary>
[Fact(Combine.Any)] public readonly partial record struct StepNeeds(Ref<Equation> Step, Ref<Equation> For);

/// <summary>A table whose rows something names, which must be there then.</summary>
[Fact(Combine.Any)] public readonly partial record struct NamedIn(Ref<Owner> Owner, Ref<Declared> Table);

/// <summary>A table that something needs which is no solution: what the pipeline gives out, a rule, or a row function that anything calls.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsNeededPlainly(Ref<Declared> Table);

/// <summary>That something is part of the rows of a solution which are not those of one table alone.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUnderRows(Ref<Node> Node);

/// <summary>That something is part of what a solution finds by climbing.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUnderClimb(Ref<Node> Node);

/// <summary>Finds which steps of a pipeline need each other.</summary>
[Stage(
    Reads = [typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Equation), typeof(HeldByStep), typeof(GivenOut)],
    Rules = [typeof(ReadingOn), typeof(GoingDown)])]
public static class StepUsing
{
    [Rule] static Facts<StepLooks> Looks(Table<HeldByStep> parts, Table<Reading> readings) => from part in parts join reading in readings on part.Owner equals reading.Owner select new StepLooks(reading.Declared, part.Step);

    [Rule]
    static Facts<StepGives> Gives(Table<HeldByStep> parts, Table<Node> nodes) =>
        from part in parts join node in nodes.Rows on part.Owner equals node.Owner where node.Kind == NodeKind.Emit from fact in node.Declared select new StepGives(fact, part.Step);

    [Rule] static Facts<StepNeeds> Needs(Table<StepLooks> all, Table<StepGives> given) => from one in all join other in given on one.Table equals other.Fact where one.Step != other.Step select new StepNeeds(one.Step, other.Step);

    [Rule] static Facts<NamedIn> Names(Table<Node> nodes) => from node in nodes.Rows where Ordering.IsExpression(node.Kind) from type in node.Type from table in Bypassing.RowOf(type) select new NamedIn(node.Owner, table);

    [Rule] static Facts<IsNeededPlainly> OfPipeline(Table<GivenOut> all) => from one in all select new IsNeededPlainly(one.Fact);

    [Rule] static Facts<IsNeededPlainly> ByReading(Table<Reading> readings) => from one in readings where one.Owner.Kind is OwnerKind.Rule or OwnerKind.Function select new IsNeededPlainly(one.Declared);

    [Rule] static Facts<IsNeededPlainly> ByNaming(Table<NamedIn> all) => from one in all where one.Owner.Kind == OwnerKind.Rule select new IsNeededPlainly(one.Table);

    // A fact whose rows a solution reads otherwise than by going over them has to be kept.

    [Rule] static Facts<IsNeededPlainly> ByRows(Table<Node> nodes) => from node in nodes.Rows where node.IsUnderRows && node.Kind is NodeKind.Scan or NodeKind.FactOf or NodeKind.ColumnOf from table in node.Declared select new IsNeededPlainly(table);

    [Rule] static Facts<IsNeededPlainly> ByClimbing(Table<Node> nodes) => from node in nodes.Rows where node.IsUnderClimb && node.Kind == NodeKind.FactOf from fact in node.Declared select new IsNeededPlainly(fact);

    [Rule]
    static Facts<IsNeededPlainly> ByClimbedRows(Table<Node> nodes) =>
        from node in nodes.Rows where node.IsUnderClimb && Ordering.IsExpression(node.Kind) from type in node.Type from table in Bypassing.RowOf(type) select new IsNeededPlainly(table);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class GoingDown
{
    [Rule] static Facts<IsUnderRows> Rows(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.Solved && part.Role == 0 && part.Part.Kind != NodeKind.Scan select new IsUnderRows(part.Part);

    [Rule] static Facts<IsUnderRows> DeeperInRows(Table<Inside> parts) => from part in parts.Rows where part.Of.IsUnderRows select new IsUnderRows(part.Part);

    [Rule] static Facts<IsUnderClimb> Climbed(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.Climbed select new IsUnderClimb(part.Part);

    [Rule] static Facts<IsUnderClimb> DeeperInClimb(Table<Inside> parts) => from part in parts.Rows where part.Of.IsUnderClimb select new IsUnderClimb(part.Part);
}

[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(Equation), typeof(HeldByStep), typeof(GivenOut), typeof(byte)],
    Stages = [typeof(StepUsing)],
    Outputs = [typeof(StepNeeds), typeof(IsNeededPlainly)])]
public static partial class StepUses;
