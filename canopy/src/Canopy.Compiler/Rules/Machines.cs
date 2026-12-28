using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Where the next value sees a row only through bools that depend on the row alone, of at most 8 of them, a kernel first writes what they say into a
// byte for each row, and the table is for those classes. It is filled from a row of each class that there is.

// A state whose next value needs nothing of a row but one column of a byte is a finite machine that reads those bytes. On the CPU what it does
// for each of the 256 bytes is put into a table before the rows are gone over, and all states are moved on with a few shuffles
// (Mytkowicz, Musuvathi, Schulte, Data-Parallel Finite-State Machines, ASPLOS 2014). The states before all rows are then found by themselves,
// and what else is done for a row no longer waits for the row before it.

/// <summary>That something is part of what says the next value of a carried state.</summary>
[Fact(Combine.Any)] public readonly partial record struct InNext(Ref<Node> State, Ref<Node> Node);

/// <summary>That the next value of a state needs more than the state and one column of the row.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsMore(Ref<Node> State);

/// <summary>That a variable has a value with a name.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsNamedValue(Ref<Node> Variable);

/// <summary>
/// That a state cannot be found by classes of rows: it, or what says its next value, is not one of those that a table takes, or it needs something
/// of a row that no bools say.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct Refused(Ref<Node> State);

/// <summary>That a state is found by no table, whatever its next value reads.</summary>
[Fact(Combine.Any)] public readonly partial record struct Unfit(Ref<Node> State);

/// <summary>A function that a step cannot be followed into: it does more than give one value.</summary>
[Fact(Combine.Any)] public readonly partial record struct NotSimple(Ref<Owner> Function);

/// <summary>A call of a function that is followed into: what it is given is seen where the function reads it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSteppedInto(Ref<Node> Call);

/// <summary>That something is part of what the next value of a state is made of, through the functions it calls.</summary>
[Fact(Combine.Any)] public readonly partial record struct InStep(Ref<Node> State, Ref<Node> Node);

/// <summary>That a value is made of another: a part, the value of a name or of a parameter, or what a function that it calls gives.</summary>
[Fact(Combine.Any)] public readonly partial record struct MadeOf(Ref<Node> State, Ref<Node> Node, Ref<Node> Part);

/// <summary>What a parameter of a function that a step calls is given.</summary>
[Fact(Combine.Any)] public readonly partial record struct PassedTo(Ref<Node> State, Ref<Node> Parameter, Ref<Node> Argument);

/// <summary>That a value depends on the state before the row.</summary>
[Fact(Combine.Union)] public readonly partial record struct Moves(Ref<Node> State, Ref<Node> Node);

/// <summary>That what a value is made of is known: a name, or a parameter that a call gives something.</summary>
[Fact(Combine.Union)] public readonly partial record struct Explained(Ref<Node> State, Ref<Node> Variable);

/// <summary>That something is looked into for what it asks of a row: it depends on the state, or is of a kind that has no bit of its own.</summary>
[Fact(Combine.Any)] public readonly partial record struct LooksInto(Ref<Node> State, Ref<Node> Node);

/// <summary>That something asks what a state is after a row: said of the solution.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsReadAfter(Ref<Node> Solved);

/// <summary>That a value is a bool.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsTruth(Ref<Node> Node);

/// <summary>A bool that depends on the row alone and that a value of the state is made of: the classes of rows are what these say.</summary>
[Fact(Combine.Any)] public readonly partial record struct Cut(Ref<Node> State, Ref<Node> Node);

/// <summary>How many of the cuts of a state are before one, and how many there are.</summary>
[Fact(Combine.Sum)] public readonly partial record struct CutsBefore(Ref<Node> State, Ref<Node> Node, long Number);

[Fact(Combine.Sum)] public readonly partial record struct CutCount(Ref<Node> State, long Number);

/// <summary>That the table of a solution is for classes of rows, which a kernel of its own finds: said of the solution and its state.</summary>
[Fact(Combine.Any)] public readonly partial record struct ClassedBy(Ref<Node> Solved, Ref<Node> State);

/// <summary>The first and last of the columns of the row that the next value reads.</summary>
[Fact(Combine.Min)] public readonly partial record struct LowRead(Ref<Node> State, int Column);

[Fact(Combine.Max)] public readonly partial record struct HighRead(Ref<Node> State, int Column);

/// <summary>That a state is found by a table: said of its node, of its solution and of the variable that holds what it was before a row.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsTabled(Ref<Node> Node);

[Fact(Combine.Any)] public readonly partial record struct IsTabledByColumn(Ref<Node> Solved);

/// <summary>The column that the table of a solution is for.</summary>
[Fact(Combine.Any)] public readonly partial record struct TabledBy(Ref<Node> Solved, Ref<Declared> Table, int Column);

[Repeat(BoundedBy = "how deep expressions are")]
static class Machines
{
    [Rule]
    static Facts<InNext> Whole(Table<SolutionStates> all, Table<Inside> parts, Table<Inside> nexts) =>
        from one in all.Rows
        where one.Count == 1
        join part in parts.Rows on one.Solution equals part.Of
        where part.Part.Kind == NodeKind.CarriedState && part.Part.Operator == 0
        join next in nexts.Rows on new { Of = part.Part, Role = 3 } equals new { next.Of, next.Role }
        select new InNext(part.Part, next.Part);

    [Rule]
    static Facts<InNext> Further(Table<InNext> all, Table<Inside> parts) =>
        from one in all
        where one.Node.Kind != NodeKind.ColumnOf && one.Node.Kind != NodeKind.Local
        join part in parts.Rows on one.Node equals part.Of
        select new InNext(one.State, part.Part);

    /// <summary>What has a name stands for its value.</summary>
    [Rule]
    static Facts<InNext> ByName(Table<InNext> all, Table<Node> names) =>
        from one in all
        where one.Node.Kind == NodeKind.Local
        join name in names.Rows on (Ref<Node>?)one.Node equals name.First
        where name.Kind == NodeKind.Named
        from value in name.Second
        select new InNext(one.State, value);
}

/// <summary>Follows the next value of a state into the functions that it calls, and finds what of it depends on the state.</summary>
[Stage(Reads = [typeof(Node), typeof(Inside), typeof(Owner), typeof(Typed), typeof(SolutionStates)], Rules = [typeof(StepFollowing)])]
public static class StepFinding
{
    static bool IsStatement(NodeKind kind) => kind is NodeKind.Assign or NodeKind.If or NodeKind.Loop or NodeKind.Break or NodeKind.Continue;

    [Rule]
    static Facts<IsSteppedInto> Followed(Table<Node> nodes, Table<Owner> owners) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Call
        join function in owners.Rows on new { node.Name, node.Owner.In, Kind = OwnerKind.Function } equals new { function.Name, function.In, function.Kind }
        where !function.NotSimple
        select new IsSteppedInto(node);

    [Rule]
    static Facts<NotSimple> Statements(Table<Owner> owners) =>
        from function in owners.Rows where function.Kind == OwnerKind.Function from node in function.Nodes.Rows where IsStatement(node.Kind) select new NotSimple(function);

    [Rule]
    static Facts<NotSimple> TwoReturns(Table<Owner> owners) =>
        from function in owners.Rows
        where function.Kind == OwnerKind.Function
        from one in function.Nodes.Rows
        where one.Kind == NodeKind.Return
        from other in function.Nodes.Rows
        where other.Kind == NodeKind.Return && other != one
        select new NotSimple(function);

    [Rule]
    static Facts<IsTruth> Truths(Table<Node> nodes) =>
        from node in nodes.Rows from type in node.Type where type.Form == TypeForm.Primitive && type.Primitive == Primitive.Bool select new IsTruth(node);
}

[Repeat(BoundedBy = "how deep expressions and calls are")]
static class StepFollowing
{
    [Rule]
    static Facts<InStep> Whole(Table<SolutionStates> all, Table<Inside> parts, Table<Inside> nexts) =>
        from one in all.Rows
        where one.Count == 1
        join part in parts.Rows on one.Solution equals part.Of
        where part.Part.Kind == NodeKind.CarriedState && part.Part.Operator == 0
        join next in nexts.Rows on new { Of = part.Part, Role = 3 } equals new { next.Of, next.Role }
        select new InStep(part.Part, next.Part);

    [Rule]
    static Facts<MadeOf> Parts(Table<InStep> all, Table<Inside> parts) =>
        from one in all
        where one.Node.Kind is not (NodeKind.ColumnOf or NodeKind.Local or NodeKind.Return) && !one.Node.IsSteppedInto
        join part in parts.Rows on one.Node equals part.Of
        select new MadeOf(one.State, one.Node, part.Part);

    [Rule]
    static Facts<MadeOf> ByName(Table<InStep> all, Table<Node> names) =>
        from one in all
        where one.Node.Kind == NodeKind.Local
        join name in names.Rows on (Ref<Node>?)one.Node equals name.First
        where name.Kind == NodeKind.Named
        from value in name.Second
        select new MadeOf(one.State, one.Node, value);

    [Rule]
    static Facts<MadeOf> ByReturn(Table<InStep> all, Table<Owner> owners) =>
        from one in all
        where one.Node.Kind == NodeKind.Call
        join function in owners.Rows on new { one.Node.Name, one.Node.Owner.In, Kind = OwnerKind.Function } equals new { function.Name, function.In, function.Kind }
        from gives in function.Nodes.Rows
        where gives.Kind == NodeKind.Return
        from value in gives.First
        select new MadeOf(one.State, one.Node, value);

    [Rule] static Facts<InStep> Further(Table<MadeOf> all) => from one in all select new InStep(one.State, one.Part);

    [Rule]
    static Facts<PassedTo> Arguments(Table<InStep> all, Table<Owner> owners, Table<Inside> arguments, Table<Inside> parameters) =>
        from one in all
        where one.Node.Kind == NodeKind.Call
        join argument in arguments.Rows on one.Node equals argument.Of
        join function in owners.Rows on new { one.Node.Name, one.Node.Owner.In, Kind = OwnerKind.Function } equals new { function.Name, function.In, function.Kind }
        join parameter in parameters.Rows on new { Of = function.Root, argument.Place, Kind = NodeKind.Local } equals new { parameter.Of, parameter.Place, parameter.Part.Kind }
        select new PassedTo(one.State, parameter.Part, argument.Part);

    [Rule]
    static Facts<MadeOf> ByParameter(Table<PassedTo> all, Table<InStep> steps) =>
        from one in all
        join step in steps on new { one.State, Node = one.Parameter } equals new { step.State, step.Node }
        select new MadeOf(one.State, one.Parameter, one.Argument);

    [Rule]
    static Facts<Moves> Itself(Table<InStep> all) => from one in all where one.Node.Kind == NodeKind.Local && one.Node == one.State.First select new Moves(one.State, one.Node);

    [Rule] static Facts<Explained> Known(Table<MadeOf> all) => from one in all where one.Node.Kind == NodeKind.Local select new Explained(one.State, one.Node);

    // A call moves with what it is given, whether or not the function reads it.
    [Rule]
    static Facts<Moves> ByArgument(Table<Moves> all, Table<Inside> arguments, Table<InStep> steps) =>
        from one in all
        join argument in arguments.Rows on one.Node equals argument.Part
        where argument.Of.Kind == NodeKind.Call
        join step in steps on new { one.State, Node = argument.Of } equals new { step.State, step.Node }
        select new Moves(one.State, argument.Of);

    [Rule]
    static Facts<Moves> ByPart(Table<Moves> all, Table<MadeOf> made) =>
        from one in all
        join of in made on new { one.State, Part = one.Node } equals new { of.State, of.Part }
        select new Moves(one.State, of.Node);
}

/// <summary>Looks into the next value of a state from the whole on, down to the bools that depend on the row alone.</summary>
[Repeat(BoundedBy = "how deep expressions and calls are")]
static class Looking
{
    static bool IsCut(Ref<Node> state, Ref<Node> node) => node.IsTruth && !state.Moves.Contains(node);

    [Rule]
    static Facts<LooksInto> Whole(Table<SolutionStates> all, Table<Inside> parts, Table<Inside> nexts) =>
        from one in all.Rows
        where one.Count == 1
        join part in parts.Rows on one.Solution equals part.Of
        where part.Part.Kind == NodeKind.CarriedState && part.Part.Operator == 0
        join next in nexts.Rows on new { Of = part.Part, Role = 3 } equals new { next.Of, next.Role }
        where next.Part.Kind != NodeKind.Const && !IsCut(part.Part, next.Part)
        select new LooksInto(part.Part, next.Part);

    [Rule]
    static Facts<LooksInto> Further(Table<LooksInto> all, Table<MadeOf> made) =>
        from one in all
        join of in made on new { one.State, one.Node } equals new { of.State, of.Node }
        where of.Part.Kind != NodeKind.Const && !IsCut(one.State, of.Part)
        select new LooksInto(one.State, of.Part);

    [Rule]
    static Facts<Cut> Found(Table<LooksInto> all, Table<MadeOf> made) =>
        from one in all
        join of in made on new { one.State, one.Node } equals new { of.State, of.Node }
        where of.Part.Kind != NodeKind.Const && IsCut(one.State, of.Part)
        select new Cut(one.State, of.Part);
}

/// <summary>Finds the classes of rows that the next value of a state can tell apart.</summary>
[Stage(
    Reads = [
        typeof(Node), typeof(SolutionStates), typeof(Inside), typeof(InStep), typeof(MadeOf), typeof(Moves), typeof(Explained), typeof(IsTruth), typeof(NotSimple), typeof(PassedTo), typeof(Owner), typeof(Typed)],
    Rules = [typeof(Looking)])]
public static class Cutting
{
    static bool IsPlain(NodeKind kind) =>
        kind is NodeKind.Local or NodeKind.Const or NodeKind.Unary or NodeKind.Binary or NodeKind.Convert or NodeKind.Choose or NodeKind.HasValue
            or NodeKind.ValueOf or NodeKind.Some or NodeKind.None or NodeKind.Call or NodeKind.Items or NodeKind.Append or NodeKind.Absent;

    [Rule] static Facts<Refused> Other(Table<LooksInto> all) => from one in all where !IsPlain(one.Node.Kind) select new Refused(one.State);

    /// <summary>A number of the row itself, which no bool says.</summary>
    [Rule]
    static Facts<Refused> Unseen(Table<LooksInto> all) =>
        from one in all
        where one.Node.Kind == NodeKind.Local && one.Node != one.State.First && !one.State.Explained.Contains(one.Node)
        select new Refused(one.State);

    [Rule]
    static Facts<Refused> Calls(Table<LooksInto> all, Table<Owner> owners) =>
        from one in all
        where one.Node.Kind == NodeKind.Call
        join function in owners.Rows on new { one.Node.Name, one.Node.Owner.In, Kind = OwnerKind.Function } equals new { function.Name, function.In, function.Kind }
        where function.NotSimple
        select new Refused(one.State);

    // A parameter has one value in the kernel that finds the classes.
    [Rule]
    static Facts<Refused> Twice(Table<PassedTo> all, Table<PassedTo> others) =>
        from one in all
        join other in others on new { one.State, one.Parameter } equals new { other.State, other.Parameter }
        where one.Argument != other.Argument
        select new Refused(one.State);

    [Rule] static Facts<CutsBefore> Each(Table<Cut> all) => from one in all select new CutsBefore(one.State, one.Node, 0);

    [Rule]
    static Facts<CutsBefore> Before(Table<Cut> all, Table<Cut> others) =>
        from one in all
        join other in others on one.State equals other.State
        where other.Node.Number < one.Node.Number
        select new CutsBefore(one.State, one.Node, 1);

    [Rule] static Facts<CutCount> Counts(Table<Cut> all) => from one in all select new CutCount(one.State, 1);

    [Rule] static Facts<Refused> TooMany(Table<CutCount> all) => from one in all where one.Number > 8 select new Refused(one.State);
}

[Stage(Reads = [typeof(Node), typeof(Inside), typeof(Owner), typeof(Declared), typeof(Field), typeof(Typed), typeof(TableColumn), typeof(CarriedCount), typeof(SolutionStates), typeof(Cut), typeof(Refused)], Rules = [typeof(Machines)])]
public static class MachineTabling
{
    /// <summary>A table moves this many states at once.</summary>
    const int Most = 64;

    static bool IsPlain(NodeKind kind) =>
        kind is NodeKind.Local or NodeKind.ColumnOf or NodeKind.Const or NodeKind.Unary or NodeKind.Binary or NodeKind.Convert or NodeKind.Choose or NodeKind.HasValue
            or NodeKind.ValueOf or NodeKind.Some or NodeKind.None or NodeKind.Call or NodeKind.Items or NodeKind.Append or NodeKind.Absent;

    [Rule] static Facts<NeedsMore> Other(Table<InNext> all) => from one in all where !IsPlain(one.Node.Kind) select new NeedsMore(one.State);

    [Rule]
    static Facts<NeedsMore> Variables(Table<InNext> all) =>
        from one in all where one.Node.Kind == NodeKind.Local && one.Node != one.State.First && !one.Node.IsNamedValue select new NeedsMore(one.State);

    [Rule] static Facts<IsNamedValue> Names(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Named from variable in node.First select new IsNamedValue(variable);

    [Rule]
    static Facts<NeedsMore> Elsewhere(Table<InNext> all) =>
        from one in all
        where one.Node.Kind == NodeKind.ColumnOf
        from rows in one.State.Owner.Root.First
        where rows.Kind != NodeKind.Scan || one.Node.First != rows.First
        select new NeedsMore(one.State);

    [Rule]
    static Facts<Unfit> Many(Table<CarriedCount> counts) => from one in counts.Rows where one.Number > Most select new Unfit(one.State);

    [Rule] static Facts<NeedsMore> UnfitColumn(Table<Unfit> all) => from one in all select new NeedsMore(one.State);

    [Rule]
    static Facts<Unfit> Totals(Table<Inside> states, Table<Inside> totals) =>
        from state in states.Rows
        where state.Part.Kind == NodeKind.CarriedState
        join total in totals.Rows on state.Of equals total.Of
        where total.Part.Kind == NodeKind.CarriedTotal
        select new Unfit(state.Part);

    /// <summary>A state has to be one number: a bool or an enum.</summary>
    [Rule]
    static Facts<Unfit> Structs(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.CarriedState
        from before in part.Part.First
        from type in before.Type
        where type.Form is not (TypeForm.Primitive or TypeForm.Named) || (type.Form == TypeForm.Named && !type.FitsByte)
        select new Unfit(part.Part);

    static int PlaceOf(Ref<Declared> table, Ref<Field> field) => table.Columns.IndexOf(field) ?? 0;

    [Rule]
    static Facts<LowRead> Low(Table<InNext> all, Table<Field> fields) =>
        from one in all
        where one.Node.Kind == NodeKind.ColumnOf
        from table in one.Node.Declared
        from field in table.Columns.Rows
        where field.Name == one.Node.Name
        select new LowRead(one.State, PlaceOf(table, field));

    [Rule]
    static Facts<HighRead> High(Table<InNext> all, Table<Field> fields) =>
        from one in all
        where one.Node.Kind == NodeKind.ColumnOf
        from table in one.Node.Declared
        from field in table.Columns.Rows
        where field.Name == one.Node.Name
        select new HighRead(one.State, PlaceOf(table, field));

    [Rule]
    static Facts<TabledBy> Found(Table<LowRead> low, Table<HighRead> high, Table<TableColumn> columns) =>
        from one in low
        join other in high on new { one.State, one.Column } equals new { other.State, other.Column }
        where !one.State.NeedsMore
        from rows in one.State.Owner.Root.First
        from table in rows.Declared
        join column in columns.Rows on new { Table = table, one.Column, Leaf = 0 } equals new { column.Table, column.Column, column.Leaf }
        where column.As == Stored.Small
        select new TabledBy(one.State.Owner.Root, table, one.Column);

    [Rule]
    static Facts<IsReadAfter> Afterwards(Table<Inside> states, Table<Inside> uses) =>
        from state in states.Rows
        where state.Part.Kind == NodeKind.CarriedState
        from after in state.Part.Second
        join use in uses.Rows on after equals use.Part
        where use.Of != state.Part
        select new IsReadAfter(state.Of);

    [Rule] static Facts<IsTabledByColumn> ByColumn(Table<TabledBy> all) => from one in all select new IsTabledByColumn(one.Solved);

    [Rule] static Facts<IsTabled> Solutions(Table<TabledBy> all) => from one in all select new IsTabled(one.Solved);

    [Rule] static Facts<IsTabled> ClassedSolutions(Table<ClassedBy> all) => from one in all select new IsTabled(one.Solved);

    [Rule]
    static Facts<IsTabled> ClassedStates(Table<ClassedBy> all) => from one in all select new IsTabled(one.State);

    [Rule]
    static Facts<IsTabled> ClassedBefores(Table<ClassedBy> all) => from one in all from before in one.State.First select new IsTabled(before);

    // Where one column of a byte does, the table is for its bytes and no kernel finds classes.
    [Rule]
    static Facts<ClassedBy> ByClasses(Table<Cut> cuts, Table<Inside> parts) =>
        from one in cuts
        where !one.State.Refused && !one.State.Unfit
        join part in parts.Rows on one.State equals part.Part
        where !part.Of.IsTabledByColumn
        from rows in part.Of.First
        where rows.Kind == NodeKind.Scan
        select new ClassedBy(part.Of, one.State);

    [Rule]
    static Facts<IsTabled> States(Table<TabledBy> all, Table<Inside> parts) =>
        from one in all join part in parts.Rows on one.Solved equals part.Of where part.Part.Kind == NodeKind.CarriedState select new IsTabled(part.Part);

    [Rule]
    static Facts<IsTabled> Befores(Table<TabledBy> all, Table<Inside> parts) =>
        from one in all
        join part in parts.Rows on one.Solved equals part.Of
        where part.Part.Kind == NodeKind.CarriedState
        from before in part.Part.First
        select new IsTabled(before);
}
