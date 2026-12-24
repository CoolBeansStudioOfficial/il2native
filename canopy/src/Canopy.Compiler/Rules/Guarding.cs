using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What most of a solution asks of a row. A processor that asks it first does almost nothing for the other rows. Lanes of a graphics card run
// together anyway, so they do not need it.

/// <summary>What a name in a solution stands for.</summary>
[Fact(Combine.Only)] public readonly partial record struct DefinedAs(Ref<Node> Variable, Ref<Node> Value);

/// <summary>That nothing comes of a result or of what is carried unless something is true, or not zero, or there.</summary>
/// <param name="OfPresence">Whether it must be there, as the value of an optional.</param>
[Fact(Combine.Any)] public readonly partial record struct AsksOf(Ref<Node> Item, bool OfPresence, Ref<Node> Node);

/// <summary>The same for a condition that is not made of others.</summary>
[Fact(Combine.Any)] public readonly partial record struct Demands(Ref<Node> Item, Ref<Node> Condition);

/// <summary>How many results and totals ask for a condition.</summary>
[Fact(Combine.Sum)] public readonly partial record struct DemandedBy(Ref<Node> Condition, int Items);

[Fact(Combine.Max)] public readonly partial record struct MostDemanded(Ref<Owner> Solution, int Items);

/// <summary>The first of the conditions that the most ask for.</summary>
[Fact(Combine.Min)] public readonly partial record struct Leading(Ref<Owner> Solution, Ref<Node> Condition);

[Fact(Combine.Any)] public readonly partial record struct SharesLead(Ref<Node> Item);

[Fact(Combine.Sum)] public readonly partial record struct DemandedBySharers(Ref<Node> Condition, int Items);

/// <summary>A condition that all ask for who ask for the first one, and what it is computed from.</summary>
[Fact(Combine.Any)] public readonly partial record struct TakesPart(Ref<Node> Condition, Ref<Node> Node);

[Fact(Combine.Sum)] public readonly partial record struct PartsOfDemand(Ref<Node> Condition, int Number);

/// <summary>A condition that is asked before anything else is done for a row. The one with the fewest parts is asked first.</summary>
[Fact(Combine.Only)] public readonly partial record struct GuardedBy(Ref<Node> Condition, int Parts);

[Fact(Combine.Sum)] public readonly partial record struct GuardCount(Ref<Owner> Solution, int Conditions);

/// <summary>What a value is for certain.</summary>
public enum Certain { False, True, None }

/// <summary>What something is where a condition does not hold.</summary>
[Fact(Combine.Any)] public readonly partial record struct TurnsInto(Ref<Node> Condition, Ref<Node> Node, Certain What);

/// <summary>The zero, or the state before a row, that something is where a condition does not hold.</summary>
[Fact(Combine.Any)] public readonly partial record struct EndsUpAs(Ref<Node> Condition, Ref<Node> Node, Ref<Node> Is);

/// <summary>That what is carried stays as it is where a condition does not hold.</summary>
[Fact(Combine.Any)] public readonly partial record struct StaysWithout(Ref<Node> Part, Ref<Node> Condition);

[Fact(Combine.Sum)] public readonly partial record struct StaysCount(Ref<Node> Part, int Conditions);

/// <summary>A result, or something that is carried, that nothing happens to where one of the conditions does not hold.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSpared(Ref<Node> Item);

/// <summary>What the CPU does with something of a solution for a row, in this order.</summary>
public enum AlongPhase
{
    /// <summary>A state is what it was before the row, until something changes it.</summary>
    Keep,

    /// <summary>What happens for every row: a change of what is carried, or a result.</summary>
    Always,

    /// <summary>A condition is asked. What follows is only done if it holds.</summary>
    Ask,

    /// <summary>The same as for every row.</summary>
    IfAsked,
}

/// <param name="Place">Its place among those of its phase.</param>
[Fact(Combine.Any)] public readonly partial record struct AlongStep(Ref<Node> Solved, AlongPhase Phase, int Place, Ref<Node> Node);

/// <summary>That something is computed for every row.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAlwaysDone(Ref<Node> Node);

/// <summary>That an expression is not made only of small numbers that a row has, and of what is quick to do with them.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSlow(Ref<Node> Node);

/// <summary>That a type has a number of 64 bits, or one with a fraction.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsWideType(Ref<Typed> Type);

/// <summary>The partitions in which some of what is done for a row of a solution is not quick.</summary>
[Fact(Combine.Union)] public readonly partial record struct HasSlowPart(Ref<Node> Solved, Ref<Partition> In);

/// <summary>That all that is done for a row is quick, and only with what the row itself has, and that all results go after those of the row before it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsQuickAlong(Ref<Partition> In, Ref<Node> Solved);

/// <summary>Finds the conditions that the most results and totals of a solution share, and what they spare.</summary>
[Stage(
    Reads = [typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Partition), typeof(DividedRule), typeof(ResultAlong), typeof(TypeColumn), typeof(byte)],
    Rules = [typeof(Demanding), typeof(TakingPart), typeof(Sparing), typeof(AlwaysDoing), typeof(Slowing)])]
public static class Guarding
{
    /// <summary>The most that is worth asking first. What takes longer to find out is mostly what the results themselves are made of.</summary>
    const int Small = 32;

    internal static bool IsBool(Ref<Node> node) => node.Type is { } type && type.Form == TypeForm.Primitive && type.Primitive == Primitive.Bool;

    internal static bool IsZero(Ref<Node>? node) => node is { } known && known.Kind == NodeKind.Const && known.Operator == 3;

    internal static bool IsNone(Ref<Node>? node) => node is { } known && known.Kind == NodeKind.None;

    internal static bool IsBinary(Ref<Node> node, BinaryKind kind) => node.Kind == NodeKind.Binary && node.Operator == (int)kind && IsBool(node);

    /// <summary>Whether what says that an optional has a value is said by its parts.</summary>
    static bool IsOpen(Ref<Node> optional) => optional.Kind is NodeKind.Some or NodeKind.None || (optional.Kind == NodeKind.Choose && (IsNone(optional.Second) || IsNone(optional.Third)));

    /// <summary>The same for a name of one.</summary>
    internal static Ref<Node>? Opened(Ref<Node> optional) => IsOpen(optional) ? optional : optional.DefinedAs is { } value && IsOpen(value) ? value : null;

    [Rule] static Facts<DefinedAs> Defined(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Named from variable in node.First from value in node.Second select new DefinedAs(variable, value);

    // The conditions.

    static bool IsWhole(Ref<Node> node) =>
        IsBool(node) && node.Kind != NodeKind.Const && node.Kind != NodeKind.Convert && !IsBinary(node, BinaryKind.And) && !(node.Kind == NodeKind.Local && node.DefinedAs is not null)
        && !(node.Kind == NodeKind.HasValue && node.First is { } optional && Opened(optional) is not null);

    [Rule] static Facts<Demands> Plainly(Table<AsksOf> all) => from one in all where !one.OfPresence && IsWhole(one.Node) select new Demands(one.Item, one.Node);

    [Rule]
    static Facts<Demands> Presences(Table<AsksOf> all, Table<Node> nodes) =>
        from one in all
        where one.OfPresence && Opened(one.Node) is null
        join node in nodes.Rows on (Ref<Node>?)one.Node equals node.First
        where node.Kind == NodeKind.HasValue
        select new Demands(one.Item, node);

    [Rule] static Facts<DemandedBy> Counted(Table<Demands> all) => from one in all group one by one.Condition into items select new DemandedBy(items.Key, items.Count());

    [Rule] static Facts<MostDemanded> Most(Table<DemandedBy> all) => from one in all select new MostDemanded(one.Condition.Owner, one.Items);

    [Rule] static Facts<Leading> Leads(Table<DemandedBy> all) => from one in all where one.Items == one.Condition.Owner.MostDemanded select new Leading(one.Condition.Owner, one.Condition);

    [Rule] static Facts<SharesLead> Sharing(Table<Demands> all) => from one in all where one.Item.Owner.Leading == one.Condition select new SharesLead(one.Item);

    [Rule] static Facts<DemandedBySharers> CountedAgain(Table<Demands> all) => from one in all where one.Item.SharesLead group one by one.Condition into items select new DemandedBySharers(items.Key, items.Count());

    [Rule] static Facts<PartsOfDemand> Sizes(Table<TakesPart> all) => from one in all group one by one.Condition into parts select new PartsOfDemand(parts.Key, parts.Count());

    [Rule] static Facts<GuardedBy> Guards(Table<PartsOfDemand> all) => from one in all where one.Number <= Small select new GuardedBy(one.Condition, one.Number);

    [Rule] static Facts<GuardCount> GuardsOf(Table<GuardedBy> all) => from one in all group one by one.Condition.Owner into conditions select new GuardCount(conditions.Key, conditions.Count());

    // What they spare.

    [Rule] static Facts<IsSpared> Results(Table<SharesLead> all) => from one in all where one.Item.Kind == NodeKind.Result && one.Item.Owner.GuardCount > 0 select new IsSpared(one.Item);

    [Rule]
    static Facts<StaysWithout> Totals(Table<Node> nodes, Table<EndsUpAs> ends) =>
        from total in nodes.Rows where total.Kind == NodeKind.CarriedTotal join end in ends on total.Second equals (Ref<Node>?)end.Node where IsZero(end.Is) select new StaysWithout(total, end.Condition);

    [Rule]
    static Facts<StaysWithout> States(Table<Inside> parts, Table<EndsUpAs> ends) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.CarriedState && part.Role == 3 join end in ends on part.Part equals end.Node where part.Of.First == end.Is select new StaysWithout(part.Of, end.Condition);

    [Rule] static Facts<StaysCount> CountedParts(Table<StaysWithout> all) => from one in all group one by one.Part into conditions select new StaysCount(conditions.Key, conditions.Count());

    [Rule] static Facts<IsSpared> Parts(Table<StaysCount> all) => from one in all where one.Part.Owner.GuardCount == one.Conditions select new IsSpared(one.Part);

    // In which order all of it is done.

    internal static bool IsDone(NodeKind kind) => kind is NodeKind.CarriedTotal or NodeKind.CarriedState or NodeKind.Result;

    [Rule]
    static Facts<AlongStep> Things(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Solved && IsDone(part.Part.Kind)
        select new AlongStep(part.Of, part.Part.IsSpared ? AlongPhase.IfAsked : AlongPhase.Always, (part.Part.Kind == NodeKind.Result ? 1 << 20 : 0) + part.Place, part.Part);

    // One after another, so that most rows need only the first.
    [Rule] static Facts<AlongStep> Questions(Table<GuardedBy> all) => from one in all select new AlongStep(one.Condition.Owner.Root, AlongPhase.Ask, one.Parts, one.Condition);

    [Rule]
    static Facts<AlongStep> Kept(Table<IsSpared> all) =>
        from one in all where one.Item.Kind == NodeKind.CarriedState from after in one.Item.Second where after.IsAlwaysDone select new AlongStep(one.Item.Owner.Root, AlongPhase.Keep, one.Item.Number, one.Item);

    // Whether it is quick.

    [Rule] static Facts<IsWideType> Wide(Table<TypeColumn> columns) => from column in columns where column.As == Stored.Wide select new IsWideType(column.Type);

    [Rule] static Facts<IsWideType> Fractions(Table<Typed> types) => from type in types.Rows where type.Form == TypeForm.Primitive && type.Primitive == Primitive.F32 select new IsWideType(type);

    [Rule] static Facts<HasSlowPart> ByCarrying(Table<DividedRule> rules, Table<Inside> parts) =>
        from one in rules join part in parts.Rows on one.Rule.Root equals part.Of where part.Part.Kind is NodeKind.CarriedTotal or NodeKind.CarriedState select new HasSlowPart(part.Of, one.In);

    [Rule]
    static Facts<HasSlowPart> ByResult(Table<ResultAlong> results) =>
        from one in results
        where one.Goes != Landing.Next || (one.Result.First is { } condition && condition.IsSlow)
        select new HasSlowPart(one.Result.Owner.Root, one.In);

    [Rule]
    static Facts<HasSlowPart> ByColumn(Table<ResultAlong> results, Table<Inside> columns) =>
        from one in results from output in one.Result.Second join column in columns.Rows on output equals column.Of where column.Part.IsSlow select new HasSlowPart(one.Result.Owner.Root, one.In);

    [Rule]
    static Facts<IsQuickAlong> Quick(Table<DividedRule> rules) =>
        from one in rules
        where one.Rule.Root.Kind == NodeKind.Solved
        from rows in one.Rule.Root.First
        where rows.Kind == NodeKind.Scan && !one.Rule.Root.HasSlowPart.Contains(one.In)
        select new IsQuickAlong(one.In, one.Rule.Root);
}

[Repeat(BoundedBy = "how deep conditions are")]
static class Demanding
{
    [Rule] static Facts<AsksOf> OfResult(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Result && node.Owner.Kind == OwnerKind.Solution from condition in node.First select new AsksOf(node, false, condition);

    [Rule] static Facts<AsksOf> OfTotal(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.CarriedTotal from amount in node.Second select new AsksOf(node, false, amount);

    [Rule]
    static Facts<AsksOf> OfBoth(Table<AsksOf> all, Table<Inside> parts) =>
        from one in all where !one.OfPresence && Guarding.IsBinary(one.Node, BinaryKind.And) join part in parts.Rows on one.Node equals part.Of select new AsksOf(one.Item, false, part.Part);

    [Rule] static Facts<AsksOf> ByName(Table<AsksOf> all) => from one in all from value in one.Node.DefinedAs where !one.OfPresence || Guarding.Opened(value) is not null select new AsksOf(one.Item, one.OfPresence, value);

    [Rule] static Facts<AsksOf> Converted(Table<AsksOf> all) => from one in all where !one.OfPresence && one.Node.Kind == NodeKind.Convert from value in one.Node.First select new AsksOf(one.Item, false, value);

    [Rule] static Facts<AsksOf> UnlessZero(Table<AsksOf> all) => from one in all where !one.OfPresence && one.Node.Kind == NodeKind.Choose && Guarding.IsZero(one.Node.Third) from condition in one.Node.First select new AsksOf(one.Item, false, condition);

    [Rule] static Facts<AsksOf> Present(Table<AsksOf> all) => from one in all where !one.OfPresence && one.Node.Kind == NodeKind.HasValue from optional in one.Node.First from opened in Guarding.Opened(optional) select new AsksOf(one.Item, true, opened);

    [Rule] static Facts<AsksOf> UnlessNone(Table<AsksOf> all) => from one in all where one.OfPresence && one.Node.Kind == NodeKind.Choose && Guarding.IsNone(one.Node.Third) from condition in one.Node.First select new AsksOf(one.Item, false, condition);

    [Rule] static Facts<AsksOf> InSecond(Table<AsksOf> all) => from one in all where one.OfPresence && one.Node.Kind == NodeKind.Choose && Guarding.IsNone(one.Node.Third) from value in one.Node.Second select new AsksOf(one.Item, true, value);

    [Rule] static Facts<AsksOf> InThird(Table<AsksOf> all) => from one in all where one.OfPresence && one.Node.Kind == NodeKind.Choose && Guarding.IsNone(one.Node.Second) from value in one.Node.Third select new AsksOf(one.Item, true, value);
}

[Repeat(BoundedBy = "how deep conditions are")]
static class TakingPart
{
    [Rule]
    static Facts<TakesPart> Itself(Table<DemandedBySharers> all) => from one in all where one.Items == one.Condition.Owner.MostDemanded select new TakesPart(one.Condition, one.Condition);

    [Rule] static Facts<TakesPart> Below(Table<TakesPart> all, Table<Inside> parts) => from one in all join part in parts.Rows on one.Node equals part.Of select new TakesPart(one.Condition, part.Part);

    [Rule] static Facts<TakesPart> ByName(Table<TakesPart> all) => from one in all from value in one.Node.DefinedAs select new TakesPart(one.Condition, value);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Sparing
{
    // What is false, true or not there for certain.

    [Rule] static Facts<TurnsInto> Itself(Table<GuardedBy> all) => from one in all select new TurnsInto(one.Condition, one.Condition, Certain.False);

    static bool IsCertain(Ref<Node> node) => node.Kind == NodeKind.None || (node.Kind == NodeKind.Const && node.Operator is 1 or 2) || (node.Kind == NodeKind.HasValue && node.First is { } value && value.Kind == NodeKind.Some);

    [Rule]
    static Facts<TurnsInto> Always(Table<GuardedBy> all, Table<Node> nodes) =>
        from one in all
        join node in nodes.Rows on one.Condition.Owner equals node.Owner
        where IsCertain(node)
        select new TurnsInto(one.Condition, node, node.Kind == NodeKind.None ? Certain.None : node.Kind == NodeKind.Const && node.Operator == 2 ? Certain.False : Certain.True);

    [Rule] static Facts<TurnsInto> ByName(Table<TurnsInto> all, Table<DefinedAs> names) => from one in all join name in names on one.Node equals name.Value select new TurnsInto(one.Condition, name.Variable, one.What);

    /// <summary>Whether one part decides what both together are.</summary>
    static bool Decides(Ref<Node> of, Certain part) => (part == Certain.False && Guarding.IsBinary(of, BinaryKind.And)) || (part == Certain.True && Guarding.IsBinary(of, BinaryKind.Or));

    [Rule] static Facts<TurnsInto> ByOne(Table<TurnsInto> all, Table<Inside> parts) => from one in all join part in parts.Rows on one.Node equals part.Part where Decides(part.Of, one.What) select new TurnsInto(one.Condition, part.Of, one.What);

    [Rule]
    static Facts<TurnsInto> ByBoth(Table<TurnsInto> all, Table<TurnsInto> others, Table<Node> nodes) =>
        from one in all
        where one.What != Certain.None
        join node in nodes.Rows on (Ref<Node>?)one.Node equals node.First
        where Guarding.IsBinary(node, BinaryKind.And) || Guarding.IsBinary(node, BinaryKind.Or)
        from second in node.Second
        join other in others on new { one.Condition, Node = second, one.What } equals new { other.Condition, other.Node, other.What }
        select new TurnsInto(one.Condition, node, one.What);

    static bool IsNot(Ref<Node> node) => node.Kind == NodeKind.Unary && node.Operator == (int)UnaryKind.Not;

    [Rule]
    static Facts<TurnsInto> Reversed(Table<TurnsInto> all, Table<Node> nodes) =>
        from one in all where one.What != Certain.None join node in nodes.Rows on (Ref<Node>?)one.Node equals node.First where IsNot(node) select new TurnsInto(one.Condition, node, one.What == Certain.True ? Certain.False : Certain.True);

    [Rule]
    static Facts<TurnsInto> NotThere(Table<TurnsInto> all, Table<Node> nodes) =>
        from one in all where one.What == Certain.None join node in nodes.Rows on (Ref<Node>?)one.Node equals node.First where node.Kind == NodeKind.HasValue select new TurnsInto(one.Condition, node, Certain.False);

    /// <summary>The side that a choice takes.</summary>
    static Ref<Node>? Taken(Ref<Node> choice, Certain condition) => condition == Certain.True ? choice.Second : condition == Certain.False ? choice.Third : null;

    [Rule]
    static Facts<TurnsInto> BySide(Table<TurnsInto> all, Table<TurnsInto> sides, Table<Node> nodes) =>
        from one in all
        join node in nodes.Rows on (Ref<Node>?)one.Node equals node.First
        where node.Kind == NodeKind.Choose
        from taken in Taken(node, one.What)
        join side in sides on new { one.Condition, Node = taken } equals new { side.Condition, side.Node }
        select new TurnsInto(one.Condition, node, side.What);

    [Rule]
    static Facts<TurnsInto> ByBothSides(Table<TurnsInto> all, Table<TurnsInto> others, Table<Node> nodes) =>
        from one in all
        join node in nodes.Rows on (Ref<Node>?)one.Node equals node.Second
        where node.Kind == NodeKind.Choose
        from third in node.Third
        join other in others on new { one.Condition, Node = third, one.What } equals new { other.Condition, other.Node, other.What }
        select new TurnsInto(one.Condition, node, one.What);

    // What is zero or the state before.

    [Rule]
    static Facts<EndsUpAs> Zeros(Table<GuardedBy> all, Table<Node> nodes) => from one in all join node in nodes.Rows on one.Condition.Owner equals node.Owner where Guarding.IsZero(node) select new EndsUpAs(one.Condition, node, node);

    [Rule]
    static Facts<EndsUpAs> Before(Table<GuardedBy> all, Table<Node> nodes) =>
        from one in all join node in nodes.Rows on one.Condition.Owner equals node.Owner where node.Kind == NodeKind.CarriedState from before in node.First select new EndsUpAs(one.Condition, before, before);

    [Rule] static Facts<EndsUpAs> Called(Table<EndsUpAs> all, Table<DefinedAs> names) => from one in all join name in names on one.Node equals name.Value select new EndsUpAs(one.Condition, name.Variable, one.Is);

    [Rule]
    static Facts<EndsUpAs> Converted(Table<EndsUpAs> all, Table<Node> nodes) =>
        from one in all where Guarding.IsZero(one.Is) join node in nodes.Rows on (Ref<Node>?)one.Node equals node.First where node.Kind == NodeKind.Convert select new EndsUpAs(one.Condition, node, one.Is);

    [Rule]
    static Facts<EndsUpAs> OnSide(Table<TurnsInto> all, Table<EndsUpAs> sides, Table<Node> nodes) =>
        from one in all
        join node in nodes.Rows on (Ref<Node>?)one.Node equals node.First
        where node.Kind == NodeKind.Choose
        from taken in Taken(node, one.What)
        join side in sides on new { one.Condition, Node = taken } equals new { side.Condition, side.Node }
        select new EndsUpAs(one.Condition, node, side.Is);

    [Rule]
    static Facts<EndsUpAs> OnBothSides(Table<EndsUpAs> all, Table<EndsUpAs> others, Table<Node> nodes) =>
        from one in all
        join node in nodes.Rows on (Ref<Node>?)one.Node equals node.Second
        where node.Kind == NodeKind.Choose
        from third in node.Third
        join other in others on new { one.Condition, Node = third, one.Is } equals new { other.Condition, other.Node, other.Is }
        select new EndsUpAs(one.Condition, node, one.Is);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class AlwaysDoing
{
    [Rule] static Facts<IsAlwaysDone> Itself(Table<Node> nodes) => from node in nodes.Rows where node.Owner.Kind == OwnerKind.Solution && Guarding.IsDone(node.Kind) && !node.IsSpared select new IsAlwaysDone(node);

    [Rule] static Facts<IsAlwaysDone> Below(Table<IsAlwaysDone> all, Table<Inside> parts) => from one in all join part in parts.Rows on one.Node equals part.Of select new IsAlwaysDone(part.Part);

    [Rule] static Facts<IsAlwaysDone> ByName(Table<IsAlwaysDone> all) => from one in all from value in one.Node.DefinedAs select new IsAlwaysDone(value);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Slowing
{
    static bool IsQuick(NodeKind kind) =>
        kind is NodeKind.Local or NodeKind.ColumnOf or NodeKind.Const or NodeKind.Unary or NodeKind.Binary or NodeKind.Convert or NodeKind.Choose or NodeKind.HasValue or NodeKind.ValueOf or NodeKind.Some or NodeKind.None;

    /// <summary>The row that a solution is at, if it goes over a table.</summary>
    static Ref<Node>? RowOf(Ref<Node> node) => node.Owner.Root.First is { } rows && rows.Kind == NodeKind.Scan ? rows.First : null;

    [Rule]
    static Facts<IsSlow> Itself(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Owner.Kind == OwnerKind.Solution && Ordering.IsExpression(node.Kind)
            && (!IsQuick(node.Kind) || (node.Type is { } type && type.IsWideType) || (node.Kind == NodeKind.ColumnOf && node.First != RowOf(node))
                || (node.Kind == NodeKind.Local && node.DefinedAs is null && (Ref<Node>?)node != RowOf(node)))
        select new IsSlow(node);

    [Rule] static Facts<IsSlow> ByPart(Table<IsSlow> all, Table<Inside> parts) => from one in all join part in parts.Rows on one.Node equals part.Part where Ordering.IsExpression(part.Of.Kind) select new IsSlow(part.Of);

    [Rule] static Facts<IsSlow> ByName(Table<IsSlow> all, Table<DefinedAs> names) => from one in all join name in names on one.Node equals name.Value select new IsSlow(name.Variable);
}
