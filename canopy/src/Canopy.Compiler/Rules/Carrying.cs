using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The general form: one kernel goes over rows in their order, for any number of rules. A state and totals are carried from each row to the
// next. On the CPU each core does so with a block of rows, after another kernel has found what is carried to it.

/// <summary>What a plan does with one of its facts.</summary>
/// <param name="IsDirect">Whether each row that it could be about has a place for it, and there is no table.</param>
/// <param name="HasPlaces">Whether what is made of it goes straight to such places, even if they become a table then.</param>
/// <param name="IsOfOneRule">Whether only one rule makes it.</param>
[Table] public readonly partial record struct FactIn(Ref<Partition> In, Ref<Declared> Fact, bool IsDirect, bool HasPlaces, bool IsOfOneRule);

/// <summary>That the ranges of a column cover a table exactly, one after another.</summary>
[Table] public readonly partial record struct CoveredBy(Ref<Partition> In, Ref<Declared> Owner, Ref<Name> Column, Ref<Declared> Table);

/// <summary>The variable that goes through each row of a table once and in order, if there is one.</summary>
[Fact(Combine.Only)] public readonly partial record struct RowOfAll(Ref<Node> Solved, Ref<Node> Row);

[Fact(Combine.Sum)] public readonly partial record struct TotalsOf(Ref<Node> Solved, int Number);

/// <summary>That something is carried from one block of rows to the next. A state that begins again with each range never is.</summary>
[Fact(Combine.Any)] public readonly partial record struct Carries(Ref<Node> Solved);

/// <summary>A command that goes along rows and carries something.</summary>
/// <param name="Owner">The table whose rows it goes over, or whose ranges.</param>
[Fact(Combine.Any)] public readonly partial record struct GoingAlong(Ref<Partition> In, Time At, Ref<Node> Solved, Ref<Declared> Owner);

/// <summary>Where a result goes.</summary>
public enum Landing
{
    /// <summary>It is bytes.</summary>
    Bytes,

    /// <summary>After the row before it, in columns of its own.</summary>
    Next,

    /// <summary>The same where every row has one. So each goes to the place of its row.</summary>
    Every,

    /// <summary>To the place of the row that the fact is about. Others may give something to it too, or nothing else does.</summary>
    Place, OwnPlace,
}

/// <summary>One of the results of a command that goes along rows.</summary>
/// <param name="IsFinal">Whether its facts are in their order, and nothing else makes any.</param>
[Fact(Combine.Any)] public readonly partial record struct ResultAlong(Ref<Partition> In, Time At, int Number, Ref<Node> Result, Landing Goes, bool IsFinal);

[Stage(
    Reads = [
        typeof(Partition), typeof(DividedRule), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(byte), typeof(TableColumn),
        typeof(FactIn), typeof(CoveredBy), typeof(Slot)])]
public static class Carrying
{
    [Rule]
    static Facts<RowOfAll> Itself(Table<DividedRule> rules) =>
        from one in rules.Rows
        where one.Rule.Root.Kind == NodeKind.Solved
        from rows in one.Rule.Root.First
        where rows.Kind == NodeKind.Scan
        from row in rows.First
        select new RowOfAll(one.Rule.Root, row);

    [Rule]
    static Facts<RowOfAll> InRanges(Table<DividedRule> rules, Table<CoveredBy> covers) =>
        from one in rules.Rows
        where one.Rule.Root.Kind == NodeKind.Solved
        from rows in one.Rule.Root.First
        where rows.Kind == NodeKind.Expand
        from range in rows.Second
        where range.Kind == NodeKind.ColumnOf
        from owner in range.Declared
        from column in range.Name
        join cover in covers.Rows on new { one.In, Owner = owner, Column = column } equals new { cover.In, cover.Owner, cover.Column }
        from row in rows.Third
        select new RowOfAll(one.Rule.Root, row);

    [Rule] static Facts<TotalsOf> Totals(Table<Inside> parts) => from part in parts.Rows where part.Part.Kind == NodeKind.CarriedTotal select new TotalsOf(part.Of, 1);

    [Rule]
    static Facts<Carries> Carried(Table<Inside> parts) =>
        from part in parts.Rows where part.Part.Kind == NodeKind.CarriedTotal || (part.Part.Kind == NodeKind.CarriedState && part.Part.Operator == 0) select new Carries(part.Of);

    [Rule]
    static Facts<GoingAlong> Along(Table<DividedRule> rules) =>
        from one in rules.Rows
        where one.In.Target == Target.Cpu && one.Rule.Root.Kind == NodeKind.Solved
        from rows in one.Rule.Root.First
        from table in rows.Kind == NodeKind.Scan ? rows.Declared : rows.First is { } owner ? owner.Declared : null
        select new GoingAlong(one.In, new Time(one.Step, Times.Of(one.Rule.Root.Number, 0), 0), one.Rule.Root, table);

    // Where results go.

    [Rule]
    static Facts<ResultAlong> Written(Table<GoingAlong> all, Table<Inside> parts) =>
        from one in all.Rows
        join part in parts.Rows on one.Solved equals part.Of
        where part.Part.Kind == NodeKind.Result
        from output in part.Part.Second
        where output.Kind == NodeKind.WriteBytes
        select new ResultAlong(one.In, one.At, part.Place, part.Part, Landing.Bytes, false);

    static bool IsAlways(Ref<Node>? condition) => condition is { } known && known.Kind == NodeKind.Const && known.Operator == 1;

    static Landing PlaceOf(Ref<FactIn> fact, bool isOwn, Ref<Node> result) =>
        fact.IsDirect || (fact.HasPlaces && !(isOwn && fact.IsOfOneRule)) ? (isOwn && fact.IsOfOneRule ? Landing.OwnPlace : Landing.Place)
        : isOwn && IsAlways(result.First) ? Landing.Every : Landing.Next;

    [Rule]
    static Facts<ResultAlong> Made(Table<GoingAlong> all, Table<Inside> parts, Table<FactIn> facts, Table<Inside> columns) =>
        from one in all.Rows
        join part in parts.Rows on one.Solved equals part.Of
        where part.Part.Kind == NodeKind.Result
        from output in part.Part.Second
        from table in output.Declared
        join fact in facts.Rows on new { one.In, Fact = table } equals new { fact.In, fact.Fact }
        join column in columns.Rows on new { Of = output, Place = 0 } equals new { column.Of, column.Place }
        let isOwn = one.Solved.RowOfAll == column.Part
        select new ResultAlong(one.In, one.At, part.Place, part.Part, PlaceOf(fact, isOwn, part.Part), isOwn && fact.IsOfOneRule && table.Combine != Combining.Union);

    // The command.

    [Rule] static Facts<Command> Commands(Table<GoingAlong> all) => from one in all select new Command(one.In, one.At, CommandKind.Along, null);

    static Handed ArgumentOf(Ref<GoingAlong> one, int number) => number switch
    {
        0 => Hand.Kernel(KernelForm.Along, new Label(Parameter.AlongKernel, one.At.At, 0)),
        1 => one.Solved.Carries ? Hand.Kernel(KernelForm.Measure, new Label(Parameter.AlongMeasure, one.At.At, 0)) : Hand.Number(-1),
        2 => Hand.Count(new Label(Parameter.TableRows, one.Owner.Number, 0)),
        3 => Hand.ColumnsRead(),
        4 => Hand.CountsRead(),
        5 => Hand.States(),
        6 => Hand.Number(one.Solved.TotalsOf ?? 0),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<Argument> Given(Table<GoingAlong> all) =>
        from one in all.Rows
        from slot in one.In.Slots.Part(0, 7).Rows
        select new Argument(one.In, one.At, Parameter.AlongKernel + slot.Number, 0, 0, 0, ArgumentOf(one, slot.Number), null);

    static Label RowsThrough(Ref<Node> solved) => solved.RowOfAll is { } row && row.Type is { } type && type.Declared is { } table ? new Label(Parameter.TableRows, table.Number, 0) : Labels.One();

    /// <summary>A field of what the command is told of a result: its row count, its columns, its bytes, and how many rows have one if all have.</summary>
    static Handed FieldOf(Ref<ResultAlong> one, Label rows, int field) => field switch
    {
        0 => new Handed(Giving.Record, Labels.One(), Stored.Narrow, 0),
        1 => Hand.NewCount(),
        2 => new Handed(Giving.List, Labels.One(), Stored.Narrow, 0),
        3 => one.Goes == Landing.Bytes ? Hand.NewColumn(Stored.Text) : Hand.Number(-1),
        _ => one.Goes is Landing.Place or Landing.OwnPlace ? Hand.Count(Labels.One()) : one.Goes == Landing.Every ? Hand.Count(rows) : Hand.Number(-1),
    };

    [Rule]
    static Facts<Argument> Results(Table<GoingAlong> all, Table<ResultAlong> results) =>
        from one in all.Rows
        join result in results.Rows on new { one.In, one.At } equals new { result.In, result.At }
        from slot in one.In.Slots.Part(0, 5).Rows
        select new Argument(one.In, one.At, Parameter.AlongResults, result.Number, slot.Number, 0, FieldOf(result, RowsThrough(one.Solved), slot.Number), null);

    [Rule]
    static Facts<Argument> Columns(Table<ResultAlong> results, Table<TableColumn> columns) =>
        from one in results.Rows
        where one.Goes is Landing.Next or Landing.Every
        from output in one.Result.Second
        from fact in output.Declared
        join column in columns.Rows on fact equals column.Table
        select new Argument(one.In, one.At, Parameter.AlongResults, one.Number, 2, Labels.PartOf(column.Column, column.Leaf), Hand.NewColumn(column.As), null);

    // What is changed at the places of rows: the value, and what says that there is one. A reference says that itself.

    [Rule]
    static Facts<Argument> ChangedValues(Table<ResultAlong> results, Table<TableColumn> columns) =>
        from one in results.Rows
        where one.Goes is Landing.Place or Landing.OwnPlace
        from output in one.Result.Second
        from fact in output.Declared
        join column in columns.Rows on new { Table = fact, Column = fact.Keys } equals new { column.Table, column.Column }
        select new Argument(one.In, one.At, Parameter.AlongChanges, 0, 0, Labels.PartOf(one.Number, column.Leaf), Hand.Column(new Label(Parameter.PlaceValue, fact.Number, column.Leaf)), null);

    static bool SaysItself(Ref<Declared> fact) => fact.Combine == Combining.Only && fact.Columns.At(fact.Keys) is { } value && value.Type.Form == TypeForm.Ref;

    [Rule]
    static Facts<Argument> ChangedMarks(Table<ResultAlong> results) =>
        from one in results.Rows
        where one.Goes is Landing.Place or Landing.OwnPlace
        from output in one.Result.Second
        from fact in output.Declared
        where !SaysItself(fact)
        select new Argument(one.In, one.At, Parameter.AlongChanges, 0, 0, Labels.PartOf(one.Number, 63), Hand.Column(new Label(Parameter.PlaceIsThere, fact.Number, 0)), null);

    // What its kernels do.

    [Rule]
    static Facts<Doing> Whole(Table<GoingAlong> all) => from one in all select new Doing(one.In, new Label(Parameter.AlongKernel, one.At.At, 0), -1, Task.Carry, one.Solved);

    [Rule]
    static Facts<Doing> Measured(Table<GoingAlong> all) => from one in all where one.Solved.Carries select new Doing(one.In, new Label(Parameter.AlongMeasure, one.At.At, 0), -1, Task.Carry, one.Solved);
}
