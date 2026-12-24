using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// A repeat may make rows with new keys, and the rules must bound how many. A key that is computed from a row of an unfinished table, and
// that leads back to what it was computed from, makes rows without end unless a condition limits it.

/// <summary>Which way a computed value may move away from the value that it is computed from, without an end.</summary>
public enum Drift { Same, Up, Down, Either }

/// <summary>The end of a computed value that nothing keeps it from going past.</summary>
public enum OpenEnd { Above, Below, Either }

/// <summary>A value that comes from a row of an unfinished table, itself or through others.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsTouched(Ref<Node> Node);

/// <summary>A value that follows one, the source, that a row of an unfinished table holds.</summary>
[Fact(Combine.Any)] public readonly partial record struct Derives(Ref<Node> Node, Ref<Node> Source, Drift How);

/// <summary>A column that a source holds. A row itself holds every column of its table.</summary>
[Fact(Combine.Any)] public readonly partial record struct Origin(Ref<Node> Source, Ref<Declared> Table, Ref<Name> Column);

/// <summary>That an expression has only so many values, whatever what it is computed from has: a constant, a remainder, a mask, or a choice of such.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsBoundedValue(Ref<Node> Node);

/// <summary>A row function whose result has only so many values.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsBoundedFunction(Ref<Owner> Function);

/// <summary>How many places a row function returns from.</summary>
[Fact(Combine.Sum)] public readonly partial record struct ReturnCount(Ref<Owner> Function, int Count);

/// <summary>A column whose values are computed in its repeat, so that they may be new each round.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsComputedColumn(Ref<Declared> Table, Ref<Name> Column);

/// <summary>A value that may be new in any round, so that no condition that compares with it limits anything.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsMoving(Ref<Node> Node);

/// <summary>A condition that every row of a rule must meet.</summary>
[Fact(Combine.Any)] public readonly partial record struct MustHold(Ref<Node> Node);

/// <summary>That a condition keeps what is computed from a source below some fixed value.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasCeiling(Ref<Node> Source);

[Fact(Combine.Any)] public readonly partial record struct HasFloor(Ref<Node> Source);

/// <summary>That a column of a table is computed, by some rule of its repeat, from a column of another.</summary>
[Fact(Combine.Any)] public readonly partial record struct Feeds(Ref<Declared> From, Ref<Name> Column, Ref<Declared> To, Ref<Name> Into, bool IsKey);

/// <summary>The same, by a rule that computes new values there and does not limit them.</summary>
[Fact(Combine.Any)] public readonly partial record struct Invents(Ref<Owner> Rule, Ref<Declared> From, Ref<Name> Column, Ref<Declared> To, Ref<Name> Into, OpenEnd Open);

/// <summary>That new values in a column make new rows: it is a key, or keys are computed from it.</summary>
[Fact(Combine.Any)] public readonly partial record struct ReachesKey(Ref<Declared> Table, Ref<Name> Column);

/// <summary>A column that what a rule invents leads to, and the column that it was invented from.</summary>
[Fact(Combine.Any)] public readonly partial record struct LeadsTo(Ref<Owner> Rule, Ref<Declared> At, Ref<Name> Column, Ref<Declared> Goal, Ref<Name> Back);

/// <summary>That a key of a fact can take values without end: it is no row and no type with few values.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasOpenKey(Ref<Declared> Fact);

/// <summary>A row that holds the row it was made from is one deeper, and a nested fact states how deep its rows may be.</summary>
[Fact(Combine.Any)] public readonly partial record struct Deepens(Ref<Node> Output);

/// <summary>
/// Which values of a repeat come from its own unfinished tables, what is computed from them, and whether conditions limit that. A value of
/// a type with few values, such as a bool or a byte, can take no new value without end.
/// </summary>
public static class Endless
{
    static bool IsUnfinished(Ref<Node> node) => node.Declared is { } table && Growing.IsUnfinishedIn(node, table);

    /// <summary>
    /// Whether a type has only so many values: a bool, a number of at most 16 bits, an enum, or a row, of which every table has only so many.
    /// </summary>
    internal static bool IsFinite(Ref<Node> node) => node.Type is { } type && IsFew(type);

    static bool IsFew(Ref<Typed> type) => type.Form switch
    {
        TypeForm.Primitive => type.Primitive is Primitive.Bool or Primitive.I8 or Primitive.U8 or Primitive.I16 or Primitive.U16,
        TypeForm.Named => type.Fields.Count == 0,
        TypeForm.Ref => true,
        TypeForm.Optional => type.Of is { } inside && inside.Form == TypeForm.Ref,
        _ => false,
    };


    static bool IsRow(Ref<Node> node) => node.Type is { } type && type.Form == TypeForm.Ref && type.Declared is { } table && Growing.IsUnfinishedIn(node, table);

    /// <summary>Whether a node asks an unfinished fact for its value.</summary>
    static bool Asks(Ref<Node> node) => node.Kind == NodeKind.FactOf && IsUnfinished(node) && !IsOptional(node);

    static bool IsOptional(Ref<Node> node) => node.Type is { } type && type.Form == TypeForm.Optional;

    static Ref<Name>? ValueColumn(Ref<Declared> table) => NameAt(table, table.Keys);

    // What holds a value of an unfinished table.

    [Rule]
    static Facts<Derives> Columns(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.ColumnOf && IsUnfinished(node) && !Endless.IsFinite(node) select new Derives(node, node, Drift.Same);

    [Rule] static Facts<Derives> Values(Table<Node> nodes) => from node in nodes.Rows where Asks(node) && !Endless.IsFinite(node) select new Derives(node, node, Drift.Same);

    [Rule]
    static Facts<Derives> AtVariables(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Present
        from fact in node.Second
        where fact.Kind == NodeKind.FactOf && IsUnfinished(fact)
        from variable in node.Third
        where !Endless.IsFinite(variable)
        select new Derives(variable, fact, Drift.Same);

    // A row of a nested table that is given to a function may be asked for any of its columns there.
    [Rule]
    static Facts<Derives> InCalls(Table<Node> nodes, Table<Inside> parts) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Call && !Endless.IsFinite(node) && !node.IsBoundedValue
        join part in parts.Rows on node equals part.Of
        where part.Part.Kind == NodeKind.Local && IsRow(part.Part)
        select new Derives(node, part.Part, Drift.Either);

    [Rule] static Facts<Origin> OfColumns(Table<Derives> all) => from one in all where one.Source.Kind == NodeKind.ColumnOf from table in one.Source.Declared from name in one.Source.Name select new Origin(one.Source, table, name);

    [Rule] static Facts<Origin> OfValues(Table<Derives> all) => from one in all where one.Source.Kind == NodeKind.FactOf from table in one.Source.Declared from name in ValueColumn(table) select new Origin(one.Source, table, name);

    [Rule]
    static Facts<Origin> OfRows(Table<Derives> all) =>
        from one in all
        where one.Source.Kind == NodeKind.Local
        from type in one.Source.Type
        from table in type.Declared
        from column in table.Columns.Rows
        select new Origin(one.Source, table, column.Name);

    // What a condition that every row meets says: both sides of an "and" too.

    [Rule]
    static Facts<MustHold> Filters(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Filter && node.IsFollowed from condition in node.Second select new MustHold(condition);

    /// <summary>Whether a value is one of only so many in every round: not computed in the repeat, though it may be passed on by it.</summary>
    static bool IsFixed(Ref<Node> node) => !node.IsMoving;

    [Rule]
    static Facts<ReturnCount> Returns(Table<Owner> owners) =>
        from function in owners.Rows where function.Kind == OwnerKind.Function from node in function.Nodes.Rows where node.Kind == NodeKind.Return select new ReturnCount(function, 1);

    [Rule]
    static Facts<IsMoving> ComputedHere(Table<Derives> all) => from one in all where one.How != Drift.Same select new IsMoving(one.Node);

    [Rule]
    static Facts<IsMoving> ComputedElsewhere(Table<Derives> all, Table<Origin> origins, Table<IsComputedColumn> computed) =>
        from one in all
        join origin in origins on one.Source equals origin.Source
        join column in computed on new { origin.Table, origin.Column } equals new { column.Table, column.Column }
        select new IsMoving(one.Node);

    /// <summary>Whether a comparison says that one of its operands, the first or the second, is not above the other.</summary>
    static bool Holds(BinaryKind kind, bool isFirst) => kind switch
    {
        BinaryKind.Less or BinaryKind.LessOrEqual => isFirst,
        BinaryKind.Greater or BinaryKind.GreaterOrEqual => !isFirst,
        BinaryKind.Equal => true,
        _ => false,
    };

    static bool IsBelow(Ref<Node> node, bool isFirst) => node.Kind == NodeKind.Binary && Holds((BinaryKind)node.Operator, isFirst);

    static bool IsAbove(Ref<Node> node, bool isFirst) => node.Kind == NodeKind.Binary && Holds((BinaryKind)node.Operator, !isFirst);

    [Rule]
    static Facts<HasCeiling> CeilingOfFirst(Table<MustHold> all, Table<Derives> carried) =>
        from one in all
        where IsBelow(one.Node, true)
        from side in one.Node.First
        from other in one.Node.Second
        where IsFixed(other)
        join carries in carried on side equals carries.Node
        select new HasCeiling(carries.Source);

    [Rule]
    static Facts<HasCeiling> CeilingOfSecond(Table<MustHold> all, Table<Derives> carried) =>
        from one in all
        where IsBelow(one.Node, false)
        from side in one.Node.Second
        from other in one.Node.First
        where IsFixed(other)
        join carries in carried on side equals carries.Node
        select new HasCeiling(carries.Source);

    [Rule]
    static Facts<HasFloor> FloorOfFirst(Table<MustHold> all, Table<Derives> carried) =>
        from one in all
        where IsAbove(one.Node, true)
        from side in one.Node.First
        from other in one.Node.Second
        where IsFixed(other)
        join carries in carried on side equals carries.Node
        select new HasFloor(carries.Source);

    [Rule]
    static Facts<HasFloor> FloorOfSecond(Table<MustHold> all, Table<Derives> carried) =>
        from one in all
        where IsAbove(one.Node, false)
        from side in one.Node.Second
        from other in one.Node.First
        where IsFixed(other)
        join carries in carried on side equals carries.Node
        select new HasFloor(carries.Source);

    // A value that a join requires to be equal to one that no round changes is limited both ways.

    [Rule]
    static Facts<HasCeiling> CeilingOfKeys(Table<Node> nodes, Table<Inside> ones, Table<Inside> others, Table<Derives> carried) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Join && node.IsFollowed
        join one in ones.Rows on node equals one.Of
        where one.Role >= 2
        join other in others.Rows on new { one.Of, one.Place } equals new { other.Of, other.Place }
        where other.Role >= 2 && other.Role != one.Role && IsFixed(other.Part)
        join carries in carried on one.Part equals carries.Node
        select new HasCeiling(carries.Source);

    [Rule]
    static Facts<HasFloor> FloorOfKeys(Table<Node> nodes, Table<Inside> ones, Table<Inside> others, Table<Derives> carried) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Join && node.IsFollowed
        join one in ones.Rows on node equals one.Of
        where one.Role >= 2
        join other in others.Rows on new { one.Of, one.Place } equals new { other.Of, other.Place }
        where other.Role >= 2 && other.Role != one.Role && IsFixed(other.Part)
        join carries in carried on one.Part equals carries.Node
        select new HasFloor(carries.Source);

    // What a range has at a place is there only for places inside it, so a place that must have something is limited both ways.

    [Rule]
    static Facts<HasCeiling> CeilingOfPlaces(Table<Node> nodes, Table<Derives> carried) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Present && node.IsFollowed
        from at in node.Second
        where at.Kind == NodeKind.RangeAt
        from index in at.Second
        join carries in carried on index equals carries.Node
        select new HasCeiling(carries.Source);

    [Rule]
    static Facts<HasFloor> FloorOfPlaces(Table<Node> nodes, Table<Derives> carried) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Present && node.IsFollowed
        from at in node.Second
        where at.Kind == NodeKind.RangeAt
        from index in at.Second
        join carries in carried on index equals carries.Node
        select new HasFloor(carries.Source);

    // Which columns are computed from which.

    static Ref<Name>? NameAt(Ref<Declared> fact, int place) => fact.Columns.At(place) is { } field ? field.Name : null;

    /// <summary>
    /// Whether a column of a fact can lead to rows that differ: a key, or the one value of a key, which may become part of one. A value alone
    /// makes no row, so only what comes back through a key has no end.
    /// </summary>
    static bool IsKey(Ref<Declared> fact, int place) => place < fact.Keys || (fact.Combine == Combining.Only && place == fact.Keys && fact.HasOpenKey);

    // One value of each key makes no more rows than there are keys, so it leads to new ones only if a key of its fact can itself take new values.
    [Rule]
    static Facts<HasOpenKey> OpenKeys(Table<Declared> tables) =>
        from fact in tables.Rows
        where fact.Combine == Combining.Only
        from column in fact.Columns.Rows
        where (fact.Columns.IndexOf(column) ?? 0) < fact.Keys && !IsFew(column.Type)
        select new HasOpenKey(fact);

    [Rule]
    static Facts<Feeds> Passed(Table<Owner> owners, Table<Inside> parts, Table<Derives> carried, Table<Origin> origins) =>
        from owner in owners.Rows
        where Growing.IsChecked(owner)
        from output in owner.Root.Second
        where output.Kind == NodeKind.Emit
        from fact in output.Declared
        join part in parts.Rows on output equals part.Of
        where IsKey(fact, part.Place)
        from target in NameAt(fact, part.Place)
        join carries in carried on part.Part equals carries.Node
        where carries.How == Drift.Same || IsUnlimited(carries.Source, carries.How)
        join origin in origins on carries.Source equals origin.Source
        select new Feeds(origin.Table, origin.Column, fact, target, part.Place < fact.Keys);

    [Rule]
    static Facts<Deepens> Deeper(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Emit && part.Of.Declared is { } fact && fact.Nesting > 0 && part.Part.Kind == NodeKind.Local
            && part.Part.Type is { } type && type.Declared == part.Of.Declared
        select new Deepens(part.Of);

    static bool IsUnlimited(Ref<Node> source, Drift how) =>
        (how == Drift.Up && !source.HasCeiling) || (how == Drift.Down && !source.HasFloor) || (how == Drift.Either && !(source.HasCeiling && source.HasFloor));

    static OpenEnd EndOf(Ref<Node> source, Drift how) =>
        how == Drift.Up || (how == Drift.Either && source.HasFloor) ? OpenEnd.Above : how == Drift.Down || source.HasCeiling ? OpenEnd.Below : OpenEnd.Either;

    [Rule]
    static Facts<Invents> Invented(Table<Owner> owners, Table<Inside> parts, Table<Derives> carried, Table<Origin> origins) =>
        from owner in owners.Rows
        where Growing.IsChecked(owner)
        from output in owner.Root.Second
        where output.Kind == NodeKind.Emit && !output.Deepens
        from fact in output.Declared
        join part in parts.Rows on output equals part.Of
        where IsKey(fact, part.Place)
        from target in NameAt(fact, part.Place)
        join carries in carried on part.Part equals carries.Node
        where IsUnlimited(carries.Source, carries.How)
        join origin in origins on carries.Source equals origin.Source
        select new Invents(owner, origin.Table, origin.Column, fact, target, EndOf(carries.Source, carries.How));
}

/// <summary>
/// Which columns of a repeat are computed in it, and not only passed on. What is passed on keeps the values that it had.
/// </summary>
[Repeat(BoundedBy = "how many columns the tables of a repeat have")]
static class Stabilizing
{
    [Rule]
    static Facts<IsComputedColumn> Begin(Table<Owner> owners, Table<Inside> parts, Table<Derives> carried) =>
        from owner in owners.Rows
        where Growing.IsChecked(owner)
        from output in owner.Root.Second
        where output.Kind == NodeKind.Emit
        from fact in output.Declared
        join part in parts.Rows on output equals part.Of
        from field in fact.Columns.At(part.Place)
        join one in carried on part.Part equals one.Node
        where one.How != Drift.Same
        select new IsComputedColumn(fact, field.Name);

    [Rule]
    static Facts<IsComputedColumn> Passed(Table<Owner> owners, Table<Inside> parts, Table<Derives> carried, Table<Origin> origins, Table<IsComputedColumn> computed) =>
        from column in computed
        join origin in origins on new { column.Table, column.Column } equals new { origin.Table, origin.Column }
        join one in carried on origin.Source equals one.Source
        join part in parts.Rows on one.Node equals part.Part
        where part.Of.Kind == NodeKind.Emit
        from fact in part.Of.Declared
        from field in fact.Columns.At(part.Place)
        where Growing.IsChecked(part.Of.Owner)
        select new IsComputedColumn(fact, field.Name);
}

/// <summary>What has only so many values: constants, remainders, masks, choices of such, and functions that return such.</summary>
[Repeat(BoundedBy = "how deep expressions are nested and row functions call each other")]
static class Finitude
{
    [Rule]
    static Facts<IsBoundedValue> Constants(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Const || Endless.IsFinite(node) select new IsBoundedValue(node);

    static bool IsNatural(Ref<Node>? node) => node is { } known && known.Kind == NodeKind.Const && known.Name is { } name && name.Text.At(0) is { } first && first.Value != (byte)'-';

    static bool IsBounding(Ref<Node> node) =>
        node.Kind == NodeKind.Binary && (BinaryKind)node.Operator switch
        {
            BinaryKind.Remainder => node.Second is { } divisor && divisor.Kind == NodeKind.Const,
            BinaryKind.And => IsNatural(node.First) || IsNatural(node.Second),
            _ => false,
        };

    [Rule] static Facts<IsBoundedValue> Remainders(Table<Node> nodes) => from node in nodes.Rows where IsBounding(node) select new IsBoundedValue(node);

    [Rule]
    static Facts<IsBoundedValue> Converted(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind is NodeKind.Convert or NodeKind.Return && node.First is { } value && value.IsBoundedValue select new IsBoundedValue(node);

    [Rule]
    static Facts<IsBoundedValue> Choices(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Choose && node.Second is { } yes && yes.IsBoundedValue && node.Third is { } no && no.IsBoundedValue
        select new IsBoundedValue(node);

    // A function that returns from one place has only so many results if what it returns there has only so many values.
    [Rule]
    static Facts<IsBoundedFunction> Functions(Table<ReturnCount> counts, Table<Owner> owners) =>
        from one in counts
        where one.Count == 1
        from node in one.Function.Nodes.Rows
        where node.Kind == NodeKind.Return && node.IsBoundedValue
        select new IsBoundedFunction(one.Function);

    [Rule]
    static Facts<IsBoundedValue> Calls(Table<Node> nodes, Table<Owner> owners, Table<IsBoundedFunction> functions) =>
        from bounded in functions
        join function in owners.Rows on bounded.Function equals function
        join node in nodes.Rows on new { function.Name, function.In } equals new { node.Name, node.Owner.In }
        where node.Kind == NodeKind.Call
        select new IsBoundedValue(node);
}

/// <summary>Both sides of an "and" that must hold must hold.</summary>
[Repeat(BoundedBy = "how deep conditions are nested")]
static class Conjoined
{
    [Rule]
    static Facts<MustHold> Left(Table<MustHold> all) =>
        from one in all where one.Node.Kind == NodeKind.Binary && (BinaryKind)one.Node.Operator == BinaryKind.And from side in one.Node.First select new MustHold(side);

    [Rule]
    static Facts<MustHold> Right(Table<MustHold> all) =>
        from one in all where one.Node.Kind == NodeKind.Binary && (BinaryKind)one.Node.Operator == BinaryKind.And from side in one.Node.Second select new MustHold(side);
}

/// <summary>What a value depends on, through any operation and through variables.</summary>
[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class Touching
{
    [Rule]
    static Facts<IsTouched> Looked(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind is NodeKind.ColumnOf or NodeKind.FactOf or NodeKind.NestingOf && node.Declared is { } table && Growing.IsUnfinishedIn(node, table)
        select new IsTouched(node);

    [Rule] static Facts<IsTouched> OfParts(Table<Inside> parts) => from part in parts where part.Of.Kind <= NodeKind.SetIsUnknown && part.Part.IsTouched select new IsTouched(part.Of);

    [Rule]
    static Facts<IsTouched> OfPresent(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Present && node.Second is { } optional && optional.IsTouched
        from variable in node.Third
        select new IsTouched(variable);

    [Rule]
    static Facts<IsTouched> OfVariables(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Let && node.Third is { } value && value.IsTouched
        from variable in node.Second
        select new IsTouched(variable);
}

/// <summary>
/// What is computed from a source, and which way that may move: up or down from it, either way, or not without end, as a remainder.
/// </summary>
[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class Drifting
{

    static bool Passes(Ref<Node> node, int role) =>
        node.Kind is NodeKind.Make or NodeKind.FieldOf or NodeKind.Some or NodeKind.ValueOf or NodeKind.Convert || (node.Kind == NodeKind.Choose && role != 0);

    [Rule]
    static Facts<Derives> Passed(Table<Inside> parts, Table<Derives> carried) =>
        from one in carried
        join part in parts.Rows on one.Node equals part.Part
        where Passes(part.Of, part.Role) && !Endless.IsFinite(part.Of)
        select new Derives(part.Of, one.Source, one.How);

    // What is computed in a way that is not known may go anywhere.
    [Rule]
    static Facts<Derives> Unknown(Table<Inside> parts, Table<Derives> carried) =>
        from one in carried
        join part in parts.Rows on one.Node equals part.Part
        where part.Of.Kind is NodeKind.Unary or NodeKind.Call && !Endless.IsFinite(part.Of) && !part.Of.IsBoundedValue
        select new Derives(part.Of, one.Source, Drift.Either);

    /// <summary>Whether a value that no round changes is written as a number that is not below zero.</summary>
    static bool IsNatural(Ref<Node>? node) => node is { } known && known.Kind == NodeKind.Const && known.Name is { } name && name.Text.At(0) is { } first && first.Value != (byte)'-';

    static bool IsNegative(Ref<Node>? node) => node is { } known && known.Kind == NodeKind.Const && known.Name is { } name && name.Text.At(0) is { } first && first.Value == (byte)'-';

    static Drift Join(Drift first, Drift second) => first == Drift.Same || first == second ? second : Drift.Either;

    static Drift Added(Ref<Node>? other) => IsNatural(other) ? Drift.Up : IsNegative(other) ? Drift.Down : Drift.Either;

    static Drift Taken(Ref<Node>? other) => IsNatural(other) ? Drift.Down : IsNegative(other) ? Drift.Up : Drift.Either;

    static Ref<Node>? Other(Ref<Node> node, int role) => role == 0 ? node.Second : node.First;

    static bool IsStill(Ref<Node>? node) => node is { } known && !known.IsTouched;

    /// <summary>
    /// Whether an operation gives only as many values as its operands are, whatever is computed from what it gives: a remainder or a quotient
    /// by a value that no round changes, a shift to the right by one, and a mask.
    /// </summary>
    static bool Shrinks(Ref<Node> node, int role) => (BinaryKind)node.Operator switch
    {
        BinaryKind.Remainder or BinaryKind.Divide => IsStill(Other(node, role)),
        BinaryKind.ShiftRight or BinaryKind.ShiftRightUnsigned => role == 0 && IsStill(node.Second),
        BinaryKind.And => IsNatural(Other(node, role)),
        _ => false,
    };

    static bool IsOperator(Ref<Node> node) => node.Kind == NodeKind.Binary && !Endless.IsFinite(node);

    static bool IsBoundary(Ref<Node> node) => node.Kind == NodeKind.Binary && (BinaryKind)node.Operator is BinaryKind.Min or BinaryKind.Max;

    static Drift Grows(Ref<Node> node, int role) => (BinaryKind)node.Operator switch
    {
        BinaryKind.Add or BinaryKind.AddSaturating => Added(Other(node, role)),
        BinaryKind.Subtract or BinaryKind.SubtractSaturating => role == 0 ? Taken(node.Second) : Drift.Either,
        _ => Drift.Either,
    };

    [Rule]
    static Facts<Derives> Operated(Table<Inside> parts, Table<Derives> carried) =>
        from one in carried
        join part in parts.Rows on one.Node equals part.Part
        where IsOperator(part.Of) && !IsBoundary(part.Of) && !Shrinks(part.Of, part.Role)
        select new Derives(part.Of, one.Source, Join(one.How, Grows(part.Of, part.Role)));

    // The smaller of a value and a fixed one is never above the fixed one, so only what goes down goes on. The larger of them likewise.
    [Rule]
    static Facts<Derives> Bounded(Table<Inside> parts, Table<Derives> carried) =>
        from one in carried
        join part in parts.Rows on one.Node equals part.Part
        where IsOperator(part.Of) && IsBoundary(part.Of)
        let isMin = (BinaryKind)part.Of.Operator == BinaryKind.Min
        let isStill = IsStill(Other(part.Of, part.Role))
        where !isStill || one.How == Drift.Same || one.How == Drift.Either || one.How == (isMin ? Drift.Down : Drift.Up)
        select new Derives(part.Of, one.Source, !isStill ? Drift.Either : one.How == Drift.Either ? isMin ? Drift.Down : Drift.Up : one.How);

    [Rule]
    static Facts<Derives> Named(Table<Node> nodes, Table<Derives> carried) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Let
        from variable in node.Second
        from value in node.Third
        join one in carried on value equals one.Node
        select new Derives(variable, one.Source, one.How);
}

[Repeat(BoundedBy = "how many columns the tables of a repeat have")]
static class Returning
{
    [Rule] static Facts<LeadsTo> Begin(Table<Invents> all) => from one in all select new LeadsTo(one.Rule, one.To, one.Into, one.From, one.Column);

    [Rule]
    static Facts<LeadsTo> Go(Table<LeadsTo> all, Table<Feeds> feeds) =>
        from one in all
        join feed in feeds on new { Table = one.At, one.Column } equals new { Table = feed.From, feed.Column }
        select new LeadsTo(one.Rule, feed.To, feed.Into, one.Goal, one.Back);

    [Rule] static Facts<ReachesKey> Keys(Table<Feeds> all) => from one in all where one.IsKey select new ReachesKey(one.From, one.Column);

    [Rule]
    static Facts<ReachesKey> Before(Table<ReachesKey> all, Table<Feeds> feeds) =>
        from one in all
        join feed in feeds on new { Table = one.Table, one.Column } equals new { Table = feed.To, Column = feed.Into }
        select new ReachesKey(feed.From, feed.Column);
}
