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

/// <summary>A fact that becomes more while a rule of a repeat is applied again and again.</summary>
[Table] public readonly partial record struct GrownBy(Ref<Owner> Rule, Ref<Declared> Fact);

/// <summary>That something reads a fact, itself or in what it calls. How deep a row is nested never changes, so asking for that is no reading.</summary>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct ReadsTable(Ref<Node> Node, Ref<Declared> Fact);

/// <summary>That something reads what becomes more.</summary>
[Fact(Combine.Any)] public readonly partial record struct ReadsMore(Ref<Owner> Rule, Ref<Node> Node);

/// <summary>That a step reads what becomes more in what it does itself, not in the rows before it.</summary>
[Fact(Combine.Any)] public readonly partial record struct StepReadsMore(Ref<Owner> Rule, Ref<Node> Step);

/// <summary>That a rule goes over more than one table, or over ranges or sets, so that its steps have an order to be found.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsPlacing(Ref<Owner> Rule);

/// <summary>An expression whose value is ordered by one word, so that lists can be met by it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOneWordKey(Ref<Node> Node);

static class WordKeys
{
    [Rule] static Facts<IsOneWordKey> Ordered(Table<Node> nodes) => from node in nodes.Rows from type in node.Type where type.HasOneWord select new IsOneWordKey(node);
}

[Stage(Reads = [typeof(Node), typeof(HasOneWord)], Rules = [typeof(WordKeys)])]
public static class FindingWordKeys;

[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(byte), typeof(GrownBy)],
    Stages = [typeof(Offering), typeof(FindingOneWords), typeof(FindingWordKeys)],
    Outputs = [typeof(OffersVariable), typeof(IsRowStep), typeof(OrdersInside), typeof(ReadsMore), typeof(StepReadsMore), typeof(NeedsPlacing), typeof(IsOneWordKey)])]
public static partial class Offers;

[Stage(Reads = [typeof(Node), typeof(Inside), typeof(Owner), typeof(Name), typeof(GrownBy)], Rules = [typeof(HoldingVariables), typeof(OfferingRows), typeof(ReadingTables)])]
public static class Offering
{
    internal static bool IsStep(NodeKind kind) => kind is NodeKind.Filter or NodeKind.Let or NodeKind.Present or NodeKind.Expand or NodeKind.Members or NodeKind.Join or NodeKind.Fewer;

    /// <summary>Whether rows of a kind give what their input gives, and at most what they add.</summary>
    internal static bool GivesInput(NodeKind kind) => IsStep(kind) || kind == NodeKind.Exists;

    /// <summary>Which part of a kind of rows is a variable that they add, or -1.</summary>
    internal static int Added(NodeKind kind) => kind switch { NodeKind.Let => 1, NodeKind.Present or NodeKind.Expand or NodeKind.Members => 2, _ => -1 };

    /// <summary>
    /// Whether a part of a step is what it does itself: not the rows before it, nor the other rows that only take from it, nor what a join or such
    /// rows are looked for by on their side.
    /// </summary>
    internal static bool IsOwn(Ref<Inside> part) =>
        part.Role != 0 && !(part.Of.Kind == NodeKind.Join && part.Role == 3) && !(part.Of.Kind == NodeKind.Fewer && part.Role != 2 && part.Role != 5);

    [Rule]
    static Facts<ReadsMore> More(Table<ReadsTable> all, Table<GrownBy> grown) =>
        from one in all join fact in grown.Rows on new { Rule = one.Node.Owner, one.Fact } equals new { fact.Rule, fact.Fact } select new ReadsMore(one.Node.Owner, one.Node);

    [Rule]
    static Facts<StepReadsMore> StepsMore(Table<Inside> parts, Table<ReadsMore> more) =>
        from part in parts.Rows where IsStep(part.Of.Kind) && IsOwn(part) join read in more on part.Part equals read.Node select new StepReadsMore(part.Of.Owner, part.Of);

    [Rule]
    static Facts<NeedsPlacing> Placing(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Join || node.Kind == NodeKind.Expand || node.Kind == NodeKind.Members select new NeedsPlacing(node.Owner);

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

[Repeat(BoundedBy = "how deep rules and functions are")]
static class ReadingTables
{
    [Rule]
    static Facts<ReadsTable> Itself(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.FactOf || node.Kind == NodeKind.Scan from fact in node.Declared select new ReadsTable(node, fact);

    [Rule]
    static Facts<ReadsTable> Around(Table<ReadsTable> all, Table<Inside> parts) =>
        from one in all join part in parts on one.Node equals part.Part select new ReadsTable(part.Of, one.Fact);

    [Rule]
    static Facts<ReadsTable> Calls(Table<Node> nodes, Table<Owner> owners, Table<ReadsTable> all) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Call
        join function in owners.Rows on new { node.Name, node.Owner.In, Kind = OwnerKind.Function } equals new { function.Name, function.In, function.Kind }
        join one in all on function.Root equals one.Node
        select new ReadsTable(node, one.Fact);
}
