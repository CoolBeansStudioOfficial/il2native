using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What can be said of the relations of a rule before anyone knows on what they run: which variables they have and which are needed, and which
// steps follow each other. These facts are about nodes of the plan, so they are there once for all back ends.

/// <summary>That steps of a rule are merged into larger kernels. Without that each step has its own, and the rows that it gives are stored.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsMerging(Ref<Owner> Rule);

/// <summary>The steps that lead to the rows of a relation, itself included, back to what is not one.</summary>
[Fact(Combine.Union)] public readonly partial record struct RouteOf(Ref<Node> Relation, Ref<Node> Step);

/// <summary>What that is: rows that are stored, or those of a table.</summary>
[Fact(Combine.Only)] public readonly partial record struct RouteFrom(Ref<Node> Relation, Ref<Node> From);

/// <summary>The last step of its route that goes over others.</summary>
[Fact(Combine.Max)] public readonly partial record struct LastOver(Ref<Node> Relation, Ref<Node> Step);

/// <summary>The rows that something puts in an order or into groups: a relation, or a rule that writes bytes.</summary>
[Fact(Combine.Only)] public readonly partial record struct InputRows(Ref<Node> Node, Ref<Node> Input);

/// <summary>That rows of a rule may have different keys, because a column of the key is no number that is written there.</summary>
[Fact(Combine.Any)] public readonly partial record struct KeyVaries(Ref<Node> Output);

/// <summary>That a route has a step that leaves out rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct LeavesOut(Ref<Node> Relation);

/// <summary>That the rows of a relation are in an order in which a variable rises from each row to the next, so no two rows have the same.</summary>
[Fact(Combine.Union)] public readonly partial record struct RisesAlong(Ref<Node> Relation, Ref<Node> Variable);

/// <summary>That a relation is no more than the rows of what its route begins with, and names for values of them.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsPlain(Ref<Node> Relation);

/// <summary>That a type has one leaf, which one word orders.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasOneWord(Ref<Typed> Type);

/// <summary>That a group is found by putting its rows in an order. Without that every row that it could be about has a place.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSorted(Ref<Node> Group);

[Fact(Combine.Any)] public readonly partial record struct HasKey(Ref<Node> Group);

/// <summary>That a variable is used by more than what declares it and by more than the values of a fact's row.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUsedBesides(Ref<Node> Local);

/// <summary>
/// For members that are only put into a set with a limit: one more than the limit. So many of an unknown set are enough to make that
/// set unknown too.
/// </summary>
/// <param name="Rule">All of the rule that puts them there.</param>
[Fact(Combine.Only)] public readonly partial record struct CutAt(Ref<Node> Rule, Ref<Node> Member, int Most);

[Stage(
    Reads = [typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(IsKnownBefore), typeof(HasOneWord), typeof(Partition), typeof(DividedRule), typeof(DividedRepeat), typeof(SpreadRepeat), typeof(UnitedRepeat), typeof(GrownFact), typeof(Slot)],
    Rules = [typeof(Following), typeof(HandingDown), typeof(Holding)])]
public static class Shaping
{
    // Sets with a limit.

    [Rule]
    static Facts<IsUsedBesides> Otherwise(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.Local && !(part.Of.Kind == NodeKind.Members && part.Role == 2) && part.Of.Kind != NodeKind.Emit
        select new IsUsedBesides(part.Part);

    [Rule]
    static Facts<IsUsedBesides> InKeys(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.Emit from fact in part.Of.Declared where part.Place < fact.Keys && part.Part.Kind == NodeKind.Local select new IsUsedBesides(part.Part);

    [Rule]
    static Facts<KeyVaries> Keys(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.Emit from fact in part.Of.Declared where part.Place < fact.Keys && part.Part.Kind != NodeKind.Const select new KeyVaries(part.Of);

    [Rule]
    static Facts<CutAt> Cuts(Table<Node> nodes, Table<Inside> parts) =>
        from members in nodes.Rows
        where members.Kind == NodeKind.Members
        from member in members.Third
        where !member.IsUsedBesides
        join part in parts.Rows on member equals part.Part
        where part.Of.Kind == NodeKind.Emit
        from fact in part.Of.Declared
        where part.Place == fact.Keys && fact.Limit > 0
        select new CutAt(members.Owner.Root, member, fact.Limit + 1);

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

    [Rule] static Facts<OwnerIn> Owners(Table<DividedRule> rules) => from one in rules.Rows select new OwnerIn(one.In, one.Step, one.Rule);

    [Rule] static Facts<RunsInRounds> Rounds(Table<DividedRepeat> repeats) => from one in repeats.Rows select new RunsInRounds(one.In, one.Rules);

    [Rule]
    static Facts<OwnerIn> OfRepeats(Table<DividedRepeat> repeats, Table<Owner> owners) =>
        from repeat in repeats.Rows join rule in owners.Rows on repeat.Rules equals rule.In where rule.Kind == OwnerKind.Rule select new OwnerIn(repeat.In, repeat.Step, rule);

    [Rule]
    static Facts<OwnerIn> OfSpreading(Table<SpreadRepeat> repeats, Table<Owner> owners) =>
        from repeat in repeats.Rows join rule in owners.Rows on repeat.Rules equals rule.In where rule.Kind == OwnerKind.Rule select new OwnerIn(repeat.In, repeat.Step, rule);

    [Rule]
    static Facts<OwnerIn> OfUnited(Table<UnitedRepeat> repeats, Table<Owner> owners) =>
        from repeat in repeats.Rows join rule in owners.Rows on repeat.Rules equals rule.In where rule.Kind == OwnerKind.Rule select new OwnerIn(repeat.In, repeat.Step, rule);

    [Rule] static Facts<IsMerging> Merging(Table<OwnerIn> rules) => from one in rules.Rows where one.In.IsMerged select new IsMerging(one.Rule);

    [Rule] static Facts<IsMerging> InRepeats(Table<Owner> rules) => from rule in rules.Rows where rule.In.IsRepeat select new IsMerging(rule);

    // Which groups are sorted.

    [Rule] static Facts<HasKey> Keyed(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.Group && part.Role == 2 select new HasKey(part.Of);

    [Rule] static Facts<IsSorted> WithoutKeys(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Group && (!node.HasKey || !node.Owner.IsMerging) select new IsSorted(node);

    [Rule]
    static Facts<IsSorted> ByOtherKeys(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.Group && part.Role == 2 from type in part.Part.Type where part.Place > 0 || type.Form != TypeForm.Ref select new IsSorted(part.Of);

    [Rule]
    static Facts<IsSorted> ByTotals(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Group && part.Part.Kind == NodeKind.Total && (Combining)part.Part.Operator != Combining.Sum
        from value in part.Part.Second
        from type in value.Type
        where !type.HasOneWord
        select new IsSorted(part.Of);

    // What is put in an order.

    [Rule]
    static Facts<InputRows> OfRelations(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind is NodeKind.Number or NodeKind.RunningTotal or NodeKind.Group from input in node.First select new InputRows(node, input);

    [Rule]
    static Facts<InputRows> OfBytes(Table<Owner> owners) =>
        from owner in owners.Rows where owner.Kind == OwnerKind.Rule from output in owner.Root.Second where output.Kind == NodeKind.WriteBytes from input in owner.Root.First select new InputRows(output, input);

    // Variables that are asked for by whatever is given the rows.

    /// <summary>Once its rows are in order, bytes only need what they are made of.</summary>
    [Rule]
    static Facts<NeededAfter> ByPieces(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.WriteBytes && part.Role == 1 from variable in part.Part.UsesVariable select new NeededAfter(part.Of, variable);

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
        from node in nodes.Rows where Shaping.IsStep(node.Kind) && node.Owner.IsMerging from input in node.First where !input.IsKnownBefore from step in input.RouteOf select new RouteOf(node, step);

    [Rule] static Facts<RouteFrom> FromItself(Table<Node> nodes) => from node in nodes.Rows where Shaping.IsRelation(node.Kind) && !Shaping.IsStep(node.Kind) select new RouteFrom(node, node);

    [Rule]
    static Facts<RouteFrom> FromInput(Table<Node> nodes) =>
        from node in nodes.Rows where Shaping.IsStep(node.Kind) && node.Owner.IsMerging from input in node.First where !input.IsKnownBefore from first in input.RouteFrom select new RouteFrom(node, first);

    [Rule] static Facts<RouteFrom> FromStored(Table<Node> nodes) => from node in nodes.Rows where Shaping.IsStep(node.Kind) from input in node.First where !node.Owner.IsMerging || input.IsKnownBefore select new RouteFrom(node, input);

    // Variables.

    [Rule] static Facts<UsesVariable> Itself(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Local select new UsesVariable(node, node);

    [Rule]
    static Facts<UsesVariable> ByParts(Table<Inside> parts) =>
        from part in parts.Rows where !Shaping.IsRelation(part.Of.Kind) && !Shaping.IsRelation(part.Part.Kind) from variable in part.Part.UsesVariable select new UsesVariable(part.Of, variable);

    /// <summary>The part of a relation that is the variable it gives each row, or -1.</summary>
    static int RoleOfVariable(NodeKind kind) => kind switch { NodeKind.Scan => 0, NodeKind.Let => 1, NodeKind.Present or NodeKind.Expand or NodeKind.Members or NodeKind.Number => 2, NodeKind.RunningTotal => 3, NodeKind.Group => 1, _ => -1 };

    [Rule] static Facts<Has> OwnVariable(Table<Inside> parts) => from part in parts.Rows where part.Role == RoleOfVariable(part.Of.Kind) select new Has(part.Of, part.Part);

    [Rule] static Facts<RowIs> RowsOfTrees(Table<Inside> parts) => from part in parts.Rows where Climbing.IsSolved(part.Of.Kind) && part.Role == Ordering.RoleOfRow(part.Of.Kind) select new RowIs(part.Of, part.Part);

    // A tree has its rows and what it gives each of them.
    [Rule]
    static Facts<Has> OfTree(Table<Inside> parts) =>
        from part in parts.Rows
        where Climbing.IsSolved(part.Of.Kind) && (part.Role == Ordering.RoleOfRow(part.Of.Kind) || Climbing.ValueAt(part.Of.Kind, part.Role) >= 0)
        select new Has(part.Of, part.Part);

    [Rule]
    static Facts<Has> OfTotals(Table<Inside> parts) => from part in parts.Rows where part.Part.Kind == NodeKind.Total from result in part.Part.First select new Has(part.Of, result);

    [Rule] static Facts<IsPlain> PlainItself(Table<Node> nodes) => from node in nodes.Rows where Shaping.IsRelation(node.Kind) && !Shaping.IsStep(node.Kind) select new IsPlain(node);

    [Rule] static Facts<IsPlain> PlainNames(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let from input in node.First where input.IsPlain || !node.Owner.IsMerging select new IsPlain(node);

    // A join has the variables of both sides.
    [Rule]
    static Facts<Has> OfInput(Table<Inside> parts) =>
        from part in parts.Rows where (Shaping.IsStep(part.Of.Kind) || part.Of.Kind is NodeKind.SolveSequence or NodeKind.Number or NodeKind.RunningTotal) && (part.Role == 0 || (part.Role == 1 && part.Of.Kind == NodeKind.Join)) from variable in part.Part.Has select new Has(part.Of, variable);

    // A table is gone over in the order of its rows, and what a number is given to comes in the order of the numbers.
    [Rule] static Facts<RisesAlong> OfScans(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Scan from row in node.First select new RisesAlong(node, row);

    [Rule] static Facts<RisesAlong> OfNumbers(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Number from position in node.Second select new RisesAlong(node, position);

    // These leave rows out or add names, and what is left stays as it was.
    [Rule]
    static Facts<RisesAlong> PastSteps(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind is NodeKind.Filter or NodeKind.Let or NodeKind.Present or NodeKind.Exists or NodeKind.Fewer
        from input in node.First
        from variable in input.RisesAlong
        select new RisesAlong(node, variable);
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

[Repeat(BoundedBy = "how deep rules are")]
static class Holding
{
    static bool IsInOrder(NodeKind kind) => kind is NodeKind.Number or NodeKind.RunningTotal or NodeKind.WriteBytes;

    [Rule] static Facts<Keeps> Rows(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Scan from row in node.First select new Keeps(node, row, Located.Row);

    // A tree goes over the rows of its table, and gives each what it finds.
    static bool IsOfTable(NodeKind kind) => kind is not (NodeKind.Visit or NodeKind.SolveSequence);

    [Rule]
    static Facts<Keeps> Trees(Table<Node> nodes) =>
        from node in nodes.Rows
        where Climbing.IsSolved(node.Kind)
        from variable in node.Has
        select new Keeps(node, variable, IsOfTable(node.Kind) && variable == node.RowIs ? Located.Row : Located.Columns);

    [Rule] static Facts<Keeps> Positions(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Number from position in node.Second select new Keeps(node, position, Located.Row);

    [Rule] static Facts<Keeps> Names(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let && node.IsPlain from variable in node.Second select new Keeps(node, variable, Located.Columns);

    [Rule] static Facts<Keeps> Before(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.RunningTotal from variable in node.Third select new Keeps(node, variable, Located.Columns);

    [Rule] static Facts<Keeps> Routes(Table<Node> nodes) => from node in nodes.Rows where Shaping.IsStep(node.Kind) && !node.IsPlain from variable in node.Has select new Keeps(node, variable, Located.Columns);

    // How many rows of a group are not true is what says whether all are.
    [Rule]
    static Facts<Keeps> Groups(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.Group && part.Role == 1 select new Keeps(part.Of, part.Part, Located.Columns);

    [Rule]
    static Facts<Keeps> Totals(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.Total
        from result in part.Part.First
        select new Keeps(part.Of, result, (Combining)part.Part.Operator == Combining.All && part.Of.IsSorted ? Located.Inverted : Located.Columns);

    // What is put in an order has columns, whatever it had before.
    [Rule]
    static Facts<Keeps> Passed(Table<Node> nodes, Table<Keeps> kept) =>
        from node in nodes.Rows
        where IsInOrder(node.Kind) || (node.Kind == NodeKind.Let && node.IsPlain)
        from input in IsInOrder(node.Kind) ? node.InputRows : node.First
        join one in kept on input equals one.Relation
        select new Keeps(node, one.Variable, one.As == Located.Row && IsInOrder(node.Kind) ? Located.Columns : one.As);
}
