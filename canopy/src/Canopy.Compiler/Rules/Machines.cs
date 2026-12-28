using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Where the solver could say the class of a row by what the step asks of it (see Solving/RowClasses.cs), a kernel first writes that into a column, and the
// table is for those classes. It is filled from a row of each class that there is.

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

/// <summary>That a state is found by no table, whatever its next value reads.</summary>
[Fact(Combine.Any)] public readonly partial record struct Unfit(Ref<Node> State);

/// <summary>That something asks what a state is after a row: said of the solution.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsReadAfter(Ref<Node> Solved);

/// <summary>That the table of a solution is for classes of rows, which a kernel of its own finds: what says the class of a row.</summary>
[Fact(Combine.Any)] public readonly partial record struct ClassedBy(Ref<Node> Solved, Ref<Node> Class);

/// <summary>The first and last of the columns of the row that the next value reads.</summary>
[Fact(Combine.Min)] public readonly partial record struct LowRead(Ref<Node> State, int Column);

[Fact(Combine.Max)] public readonly partial record struct HighRead(Ref<Node> State, int Column);

/// <summary>That a state is found by a table: said of its node, of its solution and of the variables that hold what it was before a row and is after it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsTabled(Ref<Node> Node);

[Fact(Combine.Any)] public readonly partial record struct IsTabledByColumn(Ref<Node> Solved);

/// <summary>That a solution has a table, of whichever kind.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasTable(Ref<Node> Solved);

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

[Stage(Reads = [typeof(Node), typeof(Inside), typeof(Owner), typeof(Declared), typeof(Field), typeof(Typed), typeof(TableColumn), typeof(CarriedCount), typeof(SolutionStates)], Rules = [typeof(Machines)])]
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

    // Where one column of a byte does, the table is for its bytes and no kernel finds classes.
    [Rule]
    static Facts<ClassedBy> ByClasses(Table<Inside> parts, Table<Inside> classes) =>
        from one in parts.Rows
        where one.Part.Kind == NodeKind.CarriedState && !one.Part.Unfit && !one.Of.IsTabledByColumn
        join said in classes.Rows on new { Of = one.Part, Role = 4 } equals new { said.Of, said.Role }
        select new ClassedBy(one.Of, said.Part);

    [Rule] static Facts<HasTable> ForColumns(Table<TabledBy> all) => from one in all select new HasTable(one.Solved);

    [Rule] static Facts<HasTable> ForClasses(Table<ClassedBy> all) => from one in all select new HasTable(one.Solved);

    [Rule] static Facts<IsTabled> Solutions(Table<HasTable> all) => from one in all select new IsTabled(one.Solved);

    [Rule]
    static Facts<IsTabled> States(Table<Inside> parts) =>
        from part in parts.Rows where part.Part.Kind == NodeKind.CarriedState && part.Of.HasTable select new IsTabled(part.Part);

    [Rule]
    static Facts<IsTabled> Befores(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.CarriedState && part.Of.HasTable
        from before in part.Part.First
        select new IsTabled(before);

    /// <summary>What it is after a row has a column too, so whoever reads it waits for no other row either.</summary>
    [Rule]
    static Facts<IsTabled> Afters(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.CarriedState && part.Of.HasTable
        from after in part.Part.Second
        select new IsTabled(after);
}
