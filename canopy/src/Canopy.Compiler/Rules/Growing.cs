using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>What is wrong with a rule of a repeat, the first thing to say first.</summary>
public enum GrowthProblem
{
    RowWithoutPlace, ConditionMayStop, KeyMayChange, UnknownSetOfUnfinished, NeedsAll, WritesBytes, IsTotal, ComparesPlaces, ColumnMayChange, KeyWithoutCeiling, KeyWithoutFloor, KeyWithoutEither,
}

/// <summary>The tables that a repeat still adds to.</summary>
[Fact(Combine.Union)] public readonly partial record struct Unfinished(Ref<Together> In, Ref<Declared> Declared);

/// <summary>How a value follows one that it is computed from, as that one changes.</summary>
public enum Passing { Same, Reversed, Unclear }

[Fact(Combine.Any)] public readonly partial record struct Follows(Ref<Node> From, Ref<Node> To, Passing How);

/// <summary>That a value may become larger as facts are added. False is below true.</summary>
[Fact(Combine.Any)] public readonly partial record struct Rises(Ref<Node> Node);

[Fact(Combine.Any)] public readonly partial record struct Falls(Ref<Node> Node);

/// <summary>The unfinished tables whose rows something looks at, itself or in a row function it calls. Naming a row is not looking at it.</summary>
[Fact(Combine.Any)] public readonly partial record struct Looks(Ref<Node> Node, Ref<Declared> Declared);

[Fact(Combine.Any)] public readonly partial record struct LooksAtUnfinished(Ref<Node> Node);

/// <summary>A relation whose rows are followed one by one, and not only as a whole.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsFollowed(Ref<Node> Node);

[Fact(Combine.Min)] public readonly partial record struct GrowthFault(Ref<Owner> Rule, GrowthProblem Problem);

/// <summary>For <see cref="GrowthProblem.NeedsAll"/>: the first table that is needed.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeededAll(Ref<Owner> Rule, Ref<Declared> Declared);

/// <summary>For <see cref="GrowthProblem.ColumnMayChange"/>: the first such column.</summary>
[Fact(Combine.Min)] public readonly partial record struct ChangingColumn(Ref<Owner> Rule, int Column);

/// <summary>
/// Checks that the facts of a repeat only grow. As the facts it reads grow, each value stays as it is, only rises, only falls, or does
/// either. Which of these can happen follows what each value is computed from.
/// </summary>
[Stage(Reads = [typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(byte)], Rules = [typeof(Moving), typeof(Looking), typeof(Entering), typeof(Endless), typeof(Finitude), typeof(Stabilizing), typeof(Conjoined), typeof(Touching), typeof(Drifting), typeof(Returning)])]
public static class Growing
{
    [Rule]
    static Facts<Unfinished> Grown(Table<Owner> owners) =>
        from rule in owners.Rows
        where IsChecked(rule)
        from output in rule.Root.Second
        where output.Kind == NodeKind.Emit
        from fact in output.Declared
        select new Unfinished(rule.In, fact);

    internal static bool IsChecked(Ref<Owner> owner) => owner.Kind == OwnerKind.Rule && owner.In.IsRepeat;

    internal static bool IsUnfinishedIn(Ref<Node> node, Ref<Declared> table) => node.Owner.In.Unfinished.Contains(table);

    static bool IsUnfinished(Ref<Node> node) => node.Declared is { } table && IsUnfinishedIn(node, table);

    static bool RisesWith(Combining combine) => combine is Combining.Any or Combining.Max or Combining.Union;

    static bool FallsWith(Combining combine) => combine is Combining.All or Combining.Min;

    static bool IsOptional(Ref<Node> node) => node.Type is { } type && type.Form == TypeForm.Optional;

    /// <summary>The table that a type refers to a row of.</summary>
    static Ref<Declared>? RowOf(Ref<Typed>? type) =>
        type is not { } known ? null
        : known.Form == TypeForm.Ref ? known.Declared
        : known.Form == TypeForm.Optional && known.Of is { } inside && inside.Form == TypeForm.Ref ? inside.Declared
        : null;

    /// <summary>Whether a column of an unfinished fact is its value, which may still change.</summary>
    static bool IsValue(Ref<Node> column) =>
        column.Declared is { } table && table.Combine != Combining.Union && table.Keys < table.Columns.Count
        && table.Columns.At(table.Keys) is { } value && value.Name == column.Name;

    /// <summary>Whether something is said of a row that never changes once the row is there: its key, its only value, or how deep it is nested.</summary>
    internal static bool IsLasting(Ref<Node> node) =>
        node.Kind == NodeKind.NestingOf || (node.Kind == NodeKind.ColumnOf && (!IsValue(node) || (node.Declared is { } table && table.Combine == Combining.Only)));

    // Where changes come from.

    /// <summary>What asks for a fact, and gets the way that its value moves.</summary>
    static bool GetsValue(Ref<Node> node) =>
        node.Kind switch
        {
            NodeKind.FactOf => !IsOptional(node) && IsUnfinished(node),
            NodeKind.ColumnOf => IsUnfinished(node) && IsValue(node),
            NodeKind.ValueOf => node.First is { } fact && fact.Kind == NodeKind.FactOf && IsUnfinished(fact),
            _ => false,
        };

    static Combining CombineOf(Ref<Node> node) =>
        (node.Kind == NodeKind.ValueOf ? node.First is { } fact ? fact.Declared : null : node.Declared) is { } table ? table.Combine : Combining.Only;

    // A fact that is not there yet may still come, so whether it is there rises. The fact itself could do anything.
    [Rule]
    static Facts<Rises> Begin(Table<Node> nodes) =>
        from node in nodes.Rows
        where (GetsValue(node) && RisesWith(CombineOf(node)))
            || (node.Kind == NodeKind.HasValue && node.First is { } asked && asked.Kind == NodeKind.FactOf && IsUnfinished(asked))
            || (node.Kind == NodeKind.FactOf && IsOptional(node) && IsUnfinished(node))
        select new Rises(node);

    [Rule]
    static Facts<Falls> BeginDown(Table<Node> nodes) =>
        from node in nodes.Rows
        where (GetsValue(node) && FallsWith(CombineOf(node))) || (node.Kind == NodeKind.FactOf && IsOptional(node) && IsUnfinished(node))
        select new Falls(node);

    // What a present fact gives its variable.
    [Rule]
    static Facts<Rises> BeginAtVariable(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Present && node.Second is { } fact && fact.Kind == NodeKind.FactOf && IsUnfinished(fact) && RisesWith(CombineOf(fact))
        from variable in node.Third
        select new Rises(variable);

    [Rule]
    static Facts<Falls> BeginDownAtVariable(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Present && node.Second is { } fact && fact.Kind == NodeKind.FactOf && IsUnfinished(fact) && FallsWith(CombineOf(fact))
        from variable in node.Third
        select new Falls(variable);

    // How they pass on.

    [Rule]
    static Facts<Follows> OfParts(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Of.Kind <= NodeKind.SetIsUnknown && !IsHandled(part.Of, part.Role)
        select new Follows(part.Part, part.Of, HowOf(part.Of, part.Role));

    /// <summary>How an expression follows one of its parts, by which one that is.</summary>
    static Passing HowOf(Ref<Node> node, int role) => node.Kind switch
    {
        NodeKind.SetIsUnknown => Passing.Same,
        NodeKind.SetContains => role == 0 ? Passing.Same : Passing.Unclear,
        NodeKind.Choose => role == 0 ? Passing.Unclear : Passing.Same,
        NodeKind.Unary => (UnaryKind)node.Operator == UnaryKind.Not ? Passing.Reversed : Passing.Unclear,
        NodeKind.Binary => OfOperator((BinaryKind)node.Operator, role == 0, node.Type is { } type && type.Primitive == Primitive.Bool),
        _ => Passing.Unclear,
    };

    static Passing OfOperator(BinaryKind kind, bool isFirst, bool isBool) => kind switch
    {
        BinaryKind.And or BinaryKind.Or => isBool ? Passing.Same : Passing.Unclear,
        BinaryKind.Min or BinaryKind.Max or BinaryKind.AddSaturating => Passing.Same,
        BinaryKind.SubtractSaturating or BinaryKind.Greater or BinaryKind.GreaterOrEqual => isFirst ? Passing.Same : Passing.Reversed,
        BinaryKind.Less or BinaryKind.LessOrEqual => isFirst ? Passing.Reversed : Passing.Same,
        _ => Passing.Unclear,
    };

    /// <summary>What asks an optional follows what that is made of, and not the optional.</summary>
    static bool IsHandled(Ref<Node> node, int role) =>
        node.Kind is NodeKind.HasValue or NodeKind.ValueOf && node.First is { } optional && optional.Kind is NodeKind.FactOf or NodeKind.Some;

    [Rule]
    static Facts<Follows> OfOptionals(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind is NodeKind.HasValue or NodeKind.ValueOf
        from optional in node.First
        where optional.Kind == NodeKind.FactOf || (optional.Kind == NodeKind.Some && node.Kind == NodeKind.ValueOf)
        from inside in optional.First
        select new Follows(inside, node, optional.Kind == NodeKind.Some ? Passing.Same : Passing.Unclear);

    [Rule]
    static Facts<Follows> OfVariables(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Let
        from variable in node.Second
        from value in node.Third
        select new Follows(value, variable, Passing.Same);

    [Rule]
    static Facts<Follows> OfPresent(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Present
        from optional in node.Second
        where optional.Kind == NodeKind.Some
        from inside in optional.First
        from variable in node.Third
        select new Follows(inside, variable, Passing.Same);

    // What is wrong.

    static bool Moves(Ref<Node> node) => node.Rises || node.Falls;

    // Rows of an unfinished table have no lasting places, so only their columns can be used.
    [Rule]
    static Facts<GrowthFault> WithoutPlace(Table<Owner> owners, Table<Inside> parts) =>
        from owner in owners.Rows
        where IsChecked(owner)
        from node in owner.Nodes.Rows
        join part in parts.Rows on node equals part.Of
        where node.Kind != NodeKind.ColumnOf && node.Kind != NodeKind.Scan && part.Part.Kind == NodeKind.Local
            && part.Part.Type is { } type && type.Form == TypeForm.Ref && type.Declared is { } table && table.Nesting == 0 && IsUnfinishedIn(node, table)
        select new GrowthFault(owner, GrowthProblem.RowWithoutPlace);

    [Rule]
    static Facts<GrowthFault> Conditions(Table<Owner> owners) =>
        from owner in owners.Rows
        where IsChecked(owner)
        from node in owner.Nodes.Rows
        where node.IsFollowed && node.Kind == NodeKind.Filter && node.Second is { } condition && condition.Falls
        select new GrowthFault(owner, GrowthProblem.ConditionMayStop);

    [Rule]
    static Facts<GrowthFault> Keys(Table<Owner> owners) =>
        from owner in owners.Rows
        where IsChecked(owner)
        from node in owner.Nodes.Rows
        where node.IsFollowed && node.Second is { } asked
            && ((node.Kind == NodeKind.Expand && Moves(asked)) || (node.Kind == NodeKind.Members && asked.Falls) || (node.Kind == NodeKind.Present && IsUnclear(asked)))
        select new GrowthFault(owner, GrowthProblem.KeyMayChange);

    /// <summary>Whether what is in an optional may still be something else, or go away.</summary>
    static bool IsUnclear(Ref<Node> optional) => optional.Kind switch
    {
        NodeKind.FactOf => optional.First is { } row && Moves(row),
        NodeKind.Some => false,
        _ => Moves(optional),
    };

    [Rule]
    static Facts<GrowthFault> KeysOfJoins(Table<Owner> owners, Table<Inside> parts) =>
        from owner in owners.Rows
        where IsChecked(owner)
        from node in owner.Nodes.Rows
        where node.IsFollowed && node.Kind == NodeKind.Join
        join part in parts.Rows on node equals part.Of
        where part.Role >= 2 && Moves(part.Part)
        select new GrowthFault(owner, GrowthProblem.KeyMayChange);

    [Rule]
    static Facts<GrowthFault> UnknownSets(Table<Owner> owners) =>
        from owner in owners.Rows
        where IsChecked(owner)
        from node in owner.Nodes.Rows
        where node.IsFollowed && node.Kind == NodeKind.Members
            && node.Second is { } set && set.Kind == NodeKind.FactOf && set.Declared is { } sets && sets.Limit > 0
            && node.Third is { } member && RowOf(member.Type) is { } table && IsUnfinishedIn(node, table)
        select new GrowthFault(owner, GrowthProblem.UnknownSetOfUnfinished);

    // Groups, numbers and trees need all of their input.
    [Rule]
    static Facts<NeededAll> WaitForAll(Table<Owner> owners, Table<Looks> looks) =>
        from owner in owners.Rows
        where IsChecked(owner)
        from node in owner.Nodes.Rows
        where node.IsFollowed && !PassesRows(node.Kind)
        join look in looks on node equals look.Node
        select new NeededAll(owner, look.Declared);

    [Rule] static Facts<GrowthFault> NeedAll(Table<NeededAll> needed) => from one in needed select new GrowthFault(one.Rule, GrowthProblem.NeedsAll);

    public static bool PassesRows(NodeKind kind) =>
        kind is NodeKind.Unit or NodeKind.Scan or NodeKind.Let or NodeKind.Filter or NodeKind.Present or NodeKind.Members or NodeKind.Expand or NodeKind.Join;

    [Rule]
    static Facts<GrowthFault> Outputs(Table<Owner> owners) =>
        from owner in owners.Rows
        where IsChecked(owner)
        from output in owner.Root.Second
        where output.Kind == NodeKind.WriteBytes || (output.Declared is { } fact && (fact.Combine == Combining.Sum || ComparesPlaces(output, fact)))
        select new GrowthFault(
            owner,
            output.Kind == NodeKind.WriteBytes ? GrowthProblem.WritesBytes
            : output.Declared is { } made && made.Combine == Combining.Sum ? GrowthProblem.IsTotal
            : GrowthProblem.ComparesPlaces);

    static bool ComparesPlaces(Ref<Node> output, Ref<Declared> fact) =>
        fact.Combine is Combining.Min or Combining.Max && fact.Columns.At(fact.Keys) is { } value && RowOf(value.Type) is { } table && IsUnfinishedIn(output, table);

    [Rule]
    static Facts<ChangingColumn> Columns(Table<Owner> owners, Table<Inside> parts) =>
        from owner in owners.Rows
        where IsChecked(owner)
        from output in owner.Root.Second
        where output.Kind == NodeKind.Emit
        from fact in output.Declared
        join column in parts.Rows on output equals column.Of
        let isKey = column.Place < fact.Keys
        where (column.Part.Rises && (isKey || !(fact.Combine is Combining.Any or Combining.Max))) || (column.Part.Falls && (isKey || !FallsWith(fact.Combine)))
        select new ChangingColumn(owner, column.Place);

    [Rule] static Facts<GrowthFault> ColumnsChange(Table<ChangingColumn> columns) => from one in columns select new GrowthFault(one.Rule, GrowthProblem.ColumnMayChange);

    [Rule]
    static Facts<GrowthFault> WithoutEnd(Table<LeadsTo> all, Table<ReachesKey> keys, Table<Invents> invented) =>
        from one in all
        where one.At == one.Goal && one.Column == one.Back
        join key in keys on new { Table = one.Goal, Column = one.Back } equals new { key.Table, key.Column }
        join edge in invented on new { one.Rule, From = one.Goal, Column = one.Back } equals new { edge.Rule, edge.From, edge.Column }
        select new GrowthFault(one.Rule, edge.Open == OpenEnd.Above ? GrowthProblem.KeyWithoutCeiling : edge.Open == OpenEnd.Below ? GrowthProblem.KeyWithoutFloor : GrowthProblem.KeyWithoutEither);

    // What is looked at.

    [Rule] static Facts<LooksAtUnfinished> AnyLook(Table<Looks> looks) => from look in looks select new LooksAtUnfinished(look.Node);

    // What a row function finds in an unfinished table may be anything later.
    [Rule]
    static Facts<Rises> BeginInFunction(Table<Node> nodes, Table<Owner> owners) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Call
        join function in owners.Rows on new { node.Name, node.Owner.In } equals new { function.Name, function.In }
        where function.Kind == OwnerKind.Function && function.Root.LooksAtUnfinished
        select new Rises(node);

    [Rule]
    static Facts<Falls> BeginDownInFunction(Table<Node> nodes, Table<Owner> owners) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Call
        join function in owners.Rows on new { node.Name, node.Owner.In } equals new { function.Name, function.In }
        where function.Kind == OwnerKind.Function && function.Root.LooksAtUnfinished
        select new Falls(node);
}

[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class Moving
{
    [Rule]
    static Facts<Rises> Up(Table<Follows> follows) =>
        from one in follows
        where (one.How != Passing.Reversed && one.From.Rises) || (one.How != Passing.Same && one.From.Falls)
        select new Rises(one.To);

    [Rule]
    static Facts<Falls> Down(Table<Follows> follows) =>
        from one in follows
        where (one.How != Passing.Reversed && one.From.Falls) || (one.How != Passing.Same && one.From.Rises)
        select new Falls(one.To);
}

[Repeat(BoundedBy = "how deep a rule is nested, and how row functions call each other")]
static class Looking
{
    [Rule]
    static Facts<Looks> Itself(Table<Node> nodes) =>
        from node in nodes.Rows
        where LooksAtRows(node.Kind) && !Growing.IsLasting(node)
        from table in node.Declared
        where Growing.IsUnfinishedIn(node, table)
        select new Looks(node, table);

    /// <summary>Whether a node looks at rows of the table it names.</summary>
    internal static bool LooksAtRows(NodeKind kind) =>
        kind is NodeKind.Scan or NodeKind.ColumnOf or NodeKind.FactOf or NodeKind.NestingOf or NodeKind.SolveDown or NodeKind.SolveUp or NodeKind.Follow or NodeKind.Collapse or NodeKind.Visit;

    /// <summary>Whether a part of a node is the variable that goes over the rows of a table, which nothing else names.</summary>
    internal static bool GoesOver(Ref<Inside> part) =>
        (part.Of.Kind == NodeKind.SolveSequence && part.Role == 4 && part.Of.Second is null)
        || (part.Of.Kind == NodeKind.Collapse && part.Role == 3)
        || (part.Of.Kind == NodeKind.Members && part.Role == 2 && part.Of.Second is { } set && set.Declared is { } sets && set.Kind == NodeKind.FactOf && sets.Limit > 0);

    [Rule]
    static Facts<Looks> ByVariable(Table<Inside> parts) =>
        from part in parts.Rows
        where GoesOver(part)
        from type in part.Part.Type
        where type.Form == TypeForm.Ref
        from table in type.Declared
        where Growing.IsUnfinishedIn(part.Of, table)
        select new Looks(part.Of, table);

    [Rule]
    static Facts<Looks> OfPart(Table<Inside> parts, Table<Looks> looks) =>
        from look in looks
        join part in parts.Rows on look.Node equals part.Part
        select new Looks(part.Of, look.Declared);

    [Rule]
    static Facts<Looks> OfFunction(Table<Node> nodes, Table<Owner> owners, Table<Looks> looks) =>
        from look in looks
        join function in owners.Rows on look.Node equals function.Root
        where function.Kind == OwnerKind.Function
        join node in nodes.Rows on new { function.Name, function.In } equals new { node.Name, node.Owner.In }
        where node.Kind == NodeKind.Call
        select new Looks(node, look.Declared);
}

[Repeat(BoundedBy = "how many steps a rule has")]
static class Entering
{
    [Rule]
    static Facts<IsFollowed> Rows(Table<Owner> owners) =>
        from owner in owners.Rows where Growing.IsChecked(owner) from rows in owner.Root.First select new IsFollowed(rows);

    [Rule]
    static Facts<IsFollowed> Inputs(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.IsFollowed && Growing.PassesRows(node.Kind)
        from input in node.First
        select new IsFollowed(input);

    [Rule]
    static Facts<IsFollowed> OtherSides(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.IsFollowed && node.Kind == NodeKind.Join
        from other in node.Second
        select new IsFollowed(other);
}
