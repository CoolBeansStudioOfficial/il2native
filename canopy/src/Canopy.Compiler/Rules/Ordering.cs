namespace Canopy.Compiler.Rules;

/// <summary>A table whose rows a rule or a row function looks at, itself or in one that it calls.</summary>
[Fact(Combine.Any)] public readonly partial record struct Reading(Ref<Owner> Owner, Ref<Declared> Declared);

/// <summary>A relation whose rows go into those of another, except those that a group has gathered.</summary>
[Fact(Combine.Any)] public readonly partial record struct Below(Ref<Node> Relation, Ref<Node> Input);

/// <summary>The variables that together tell the rows of a relation apart.</summary>
[Fact(Combine.Any)] public readonly partial record struct TellsApart(Ref<Node> Relation, Ref<Node> Variable);

/// <summary>Something that must be the same for two rows that are equal in the order.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsDecided(Ref<Node> Node);

/// <summary>Why several values that are decided decide another one.</summary>
public enum Deciding
{
    /// <summary>All parts of an expression decide it.</summary>
    Parts,

    /// <summary>All fields of a struct decide it.</summary>
    Fields,

    /// <summary>All columns of a fact's key decide its row.</summary>
    Key,

    /// <summary>The keys of one side of a join are those of the other.</summary>
    LeftKeys, RightKeys,
}

/// <summary>One of the values that together decide another, numbered from zero.</summary>
[Fact(Combine.Any)] public readonly partial record struct Asks(Ref<Node> Node, Deciding Why, int Number, Ref<Node> For);

/// <summary>What is decided once the value with this number and all before it are.</summary>
[Fact(Combine.Any)] public readonly partial record struct Decides(Ref<Node> Node, Deciding Why, int Last, Ref<Node> Value);

/// <summary>That a value and all before it are decided.</summary>
[Fact(Combine.Any)] public readonly partial record struct Answered(Ref<Node> Node, Deciding Why, int Number);

/// <summary>That one value alone decides another.</summary>
[Fact(Combine.Any)] public readonly partial record struct Leads(Ref<Node> From, Ref<Node> To);

/// <summary>An expression inside an expression, by its number among all of them.</summary>
[Fact(Combine.Only)] public readonly partial record struct PartNumber(Ref<Inside> Part, int Number);

[Fact(Combine.Min)] public readonly partial record struct FirstPart(Ref<Node> Node, int Number);

[Fact(Combine.Max)] public readonly partial record struct LastPart(Ref<Node> Node, int Number);

/// <summary>An order in which two different rows could be equal.</summary>
[Fact(Combine.Any)] public readonly partial record struct CanTie(Ref<Owner> Order);

/// <summary>Numbers the parts of expressions.</summary>
[Stage(Reads = [typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Declared), typeof(Name), typeof(Field)])]
public static class Numbering
{
    [Rule]
    static Facts<PartNumber> Numbered(Table<Inside> parts) =>
        from one in (from part in parts.Rows where Ordering.IsExpression(part.Of.Kind) && Ordering.IsExpression(part.Part.Kind) orderby part select part).Number()
        select new PartNumber(one.Row, one.Position);

    [Rule] static Facts<FirstPart> First(Table<Inside> parts) => from part in parts.Rows from number in part.PartNumber select new FirstPart(part.Of, number);

    [Rule] static Facts<LastPart> Last(Table<Inside> parts) => from part in parts.Rows from number in part.PartNumber select new LastPart(part.Of, number);
}

/// <summary>
/// Finds which tables rules read, and whether two rows could be equal in an order. They cannot when the keys of the order decide every
/// row that went into them.
/// </summary>
[Stage(
    Reads = [typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(PartNumber), typeof(FirstPart), typeof(LastPart)],
    Rules = [typeof(ReadingOn), typeof(GoingBelow), typeof(Settling)])]
public static class Ordering
{
    internal static bool IsExpression(NodeKind kind) => kind <= NodeKind.SetIsUnknown;

    internal static bool IsRelation(NodeKind kind) => kind is >= NodeKind.Unit and <= NodeKind.Visit;

    /// <summary>Which part of a relation tells its rows apart, or -1.</summary>
    internal static int RoleOfRow(NodeKind kind) => kind switch
    {
        NodeKind.Scan => 0,
        NodeKind.Group => 1,
        NodeKind.Expand or NodeKind.Members or NodeKind.Follow => 2,
        NodeKind.Collapse or NodeKind.Visit => 3,
        NodeKind.SolveSequence or NodeKind.SolveDown => 4,
        NodeKind.SolveUp => 7,
        _ => -1,
    };

    [Rule]
    static Facts<TellsApart> Rows(Table<Inside> parts) =>
        from part in parts.Rows where part.Role == RoleOfRow(part.Of.Kind) select new TellsApart(part.Of, part.Part);

    // What decides what.

    [Rule]
    static Facts<Leads> Named(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind is NodeKind.Let or NodeKind.Present
        from second in node.Second
        from third in node.Third
        select new Leads(second, third);

    [Rule] static Facts<Leads> Back(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind is NodeKind.Let or NodeKind.Present
        from second in node.Second
        from third in node.Third
        select new Leads(third, second);

    // A position belongs to one row.
    [Rule]
    static Facts<Leads> FromPosition(Table<Below> belows, Table<TellsApart> variables) =>
        from below in belows
        where below.Relation.Kind == NodeKind.Number
        join one in variables on below.Input equals one.Relation
        from position in below.Relation.Second
        select new Leads(position, one.Variable);

    [Rule]
    static Facts<Asks> OfParts(Table<Inside> parts) =>
        from part in parts.Rows
        from number in part.PartNumber
        select new Asks(part.Of, Deciding.Parts, number - (part.Of.FirstPart ?? 0), part.Part);

    [Rule]
    static Facts<Decides> ByParts(Table<Node> nodes) =>
        from node in nodes.Rows
        from last in node.LastPart
        select new Decides(node, Deciding.Parts, last - (node.FirstPart ?? 0), node);

    [Rule]
    static Facts<Asks> OfFields(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.FieldOf
        from value in node.First
        from type in value.Type
        from field in type.Fields.Rows
        where field.Name == node.Name
        select new Asks(value, Deciding.Fields, type.Fields.IndexOf(field) ?? 0, node);

    [Rule]
    static Facts<Decides> ByFields(Table<Node> nodes) =>
        from node in nodes.Rows
        where IsExpression(node.Kind)
        from type in node.Type
        where type.Fields.Count > 0
        select new Decides(node, Deciding.Fields, type.Fields.Count - 1, node);

    /// <summary>How many columns decide a row of a fact.</summary>
    internal static int KeyOf(Ref<Declared> fact) => fact.Combine == Plan.Combining.Union ? fact.Columns.Count : fact.Keys;

    [Rule]
    static Facts<Asks> OfKeys(Table<Node> nodes) =>
        from scan in nodes.Rows
        where scan.Kind == NodeKind.Scan
        join column in nodes.Rows on scan.First equals column.First
        where column.Kind == NodeKind.ColumnOf && column.Declared == scan.Declared
        from fact in scan.Declared
        from field in fact.Columns.Rows
        where fact.IsFact && field.Name == column.Name && (fact.Columns.IndexOf(field) ?? 0) < KeyOf(fact)
        select new Asks(scan, Deciding.Key, fact.Columns.IndexOf(field) ?? 0, column);

    [Rule]
    static Facts<Decides> ByKeys(Table<Node> nodes) =>
        from scan in nodes.Rows
        where scan.Kind == NodeKind.Scan
        from fact in scan.Declared
        from row in scan.First
        where fact.IsFact
        select new Decides(scan, Deciding.Key, KeyOf(fact) - 1, row);

    [Rule]
    static Facts<Asks> OfJoins(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Join && part.Role >= 2
        select new Asks(part.Of, part.Role == 2 ? Deciding.LeftKeys : Deciding.RightKeys, part.Place, part.Part);

    // The other side has as many keys, so its last one has the number of the last one here.
    [Rule]
    static Facts<Decides> ByJoins(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Join && part.Role >= 2
        join last in parts.Rows on part.Of equals last.Of
        where last.Role == part.Role
        group last.Place by part into places
        select new Decides(places.Key.Of, places.Key.Role == 2 ? Deciding.RightKeys : Deciding.LeftKeys, places.Max(place => place), places.Key.Part);

    // What is not decided.

    [Rule]
    static Facts<CanTie> Ties(Table<Owner> owners, Table<Below> belows, Table<TellsApart> variables) =>
        from order in owners.Rows
        where order.Kind == OwnerKind.Order
        join below in belows on order.Root equals below.Relation
        join one in variables on below.Input equals one.Relation
        where !one.Variable.IsDecided
        select new CanTie(order);
}

[Repeat(BoundedBy = "how row functions call each other")]
static class ReadingOn
{
    [Rule]
    static Facts<Reading> Itself(Table<Node> nodes) =>
        from node in nodes.Rows where Looking.LooksAtRows(node.Kind) || node.Kind == NodeKind.RangePiece from table in node.Declared select new Reading(node.Owner, table);

    [Rule]
    static Facts<Reading> ByVariable(Table<Inside> parts) =>
        from part in parts.Rows
        where Looking.GoesOver(part)
        from type in part.Part.Type
        where type.Form == TypeForm.Ref
        from table in type.Declared
        select new Reading(part.Of.Owner, table);

    [Rule]
    static Facts<Reading> OfFunction(Table<Node> nodes, Table<Owner> owners, Table<Reading> readings) =>
        from reading in readings
        where reading.Owner.Kind == OwnerKind.Function
        join node in nodes.Rows on new { reading.Owner.Name, reading.Owner.In } equals new { node.Name, node.Owner.In }
        where node.Kind is NodeKind.Call or NodeKind.CallPiece
        select new Reading(node.Owner, reading.Declared);
}

[Repeat(BoundedBy = "how many steps a rule has")]
static class GoingBelow
{
    [Rule]
    static Facts<Below> Input(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Number && node.Owner.Kind == OwnerKind.Order from input in node.First select new Below(node, input);

    [Rule]
    static Facts<Below> Further(Table<Below> belows, Table<Inside> parts) =>
        from below in belows
        where below.Input.Kind != NodeKind.Group
        join part in parts.Rows on below.Input equals part.Of
        where Ordering.IsRelation(part.Part.Kind)
        select new Below(below.Relation, part.Part);
}

[Repeat(BoundedBy = "how many values follow from each other")]
static class Settling
{
    [Rule]
    static Facts<IsDecided> Constants(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Const select new IsDecided(node);

    [Rule]
    static Facts<IsDecided> Keys(Table<Owner> owners, Table<Inside> parts) =>
        from order in owners.Rows
        where order.Kind == OwnerKind.Order
        join part in parts.Rows on order.Root equals part.Of
        where part.Role == 1
        from key in part.Part.First
        select new IsDecided(key);

    [Rule] static Facts<IsDecided> Along(Table<Leads> leads) => from one in leads where one.From.IsDecided select new IsDecided(one.To);

    [Rule]
    static Facts<Answered> FirstOf(Table<Asks> asks) => from one in asks where one.Number == 0 && one.For.IsDecided select new Answered(one.Node, one.Why, 0);

    [Rule]
    static Facts<Answered> NextOf(Table<Answered> answers, Table<Asks> asks) =>
        from before in answers
        join one in asks on new { before.Node, before.Why, Number = before.Number + 1 } equals new { one.Node, one.Why, one.Number }
        where one.For.IsDecided
        select new Answered(one.Node, one.Why, one.Number);

    [Rule]
    static Facts<IsDecided> ByAll(Table<Answered> answers, Table<Decides> decides) =>
        from last in answers
        join one in decides on new { last.Node, last.Why, last.Number } equals new { one.Node, one.Why, Number = one.Last }
        select new IsDecided(one.Value);
}

/// <summary>Checks the rules of a whole project at once, and puts them into its stages.</summary>
[Pipeline(
    Inputs = [
        typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(RuleHolder), typeof(HeldRule), typeof(HeldOrder), typeof(StageClass), typeof(StageGiven),
        typeof(StageHolder), typeof(LibraryUse), typeof(LibraryBytes), typeof(LibraryRule), typeof(OwnDescription), typeof(PipelineClass), typeof(PipelineInput), typeof(PipelineStage), typeof(PipelineOutput), typeof(byte)],
    Stages = [typeof(Growing), typeof(Numbering), typeof(Ordering), typeof(Assembling), typeof(Bundling), typeof(Faults)],
    Outputs = [
        typeof(Reading), typeof(HasUnread), typeof(IsBrokenStage), typeof(IsBrokenPipeline), typeof(HoldsAt), typeof(RuleInStage), typeof(StepAfter), typeof(MadeIn), typeof(BundledOwner), typeof(BundledTable), typeof(BundledType), typeof(Fault), typeof(FirstFault), typeof(FaultNumber),
        typeof(FaultSize), typeof(FirstCause)])]
public static partial class ProgramCheck;
