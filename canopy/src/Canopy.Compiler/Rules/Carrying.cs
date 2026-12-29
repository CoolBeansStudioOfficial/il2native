using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The general form: one kernel goes over rows in their order, for any number of rules. A state and totals are carried from each row to the
// next. On the CPU each core does so with a block of rows, after another kernel has found what is carried to it.

/// <summary>That the ranges of a column cover a table exactly, one after another.</summary>
[Table] public readonly partial record struct CoveredBy(Ref<Partition> In, Ref<Declared> Owner, Ref<Name> Column, Ref<Declared> Table);

/// <summary>The variable that goes through each row of a table once and in order, if there is one.</summary>
[Fact(Combine.Only)] public readonly partial record struct RowOfAll(Ref<Node> Solved, Ref<Node> Row);

[Fact(Combine.Sum)] public readonly partial record struct TotalsOf(Ref<Node> Solved, long Number);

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

/// <summary>How many columns the results before one of a solution's write.</summary>
[Fact(Combine.Sum)] public readonly partial record struct ColumnsBefore(Ref<Node> Result, int Number);

/// <summary>Which of the commands of its solution gives a result.</summary>
[Fact(Combine.Only)] public readonly partial record struct GivenIn(Ref<Node> Result, int Group);

/// <summary>How many results before it the same command gives.</summary>
[Fact(Combine.Sum)] public readonly partial record struct NumberInGroup(Ref<Node> Result, int Number);

/// <summary>That a solution has a command that goes along its rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct AlongGroup(Ref<Partition> In, int Step, Ref<Node> Solved, int Group);

/// <summary>One of the results of a command that goes along rows.</summary>
/// <param name="Number">Its place among all results of its solution.</param>
/// <param name="Item">Its place among those that its command gives.</param>
/// <param name="IsFinal">Whether its facts are in their order, and nothing else makes any.</param>
/// <param name="Folds">What each core keeps of its rows with the same key, as <see cref="Parallel.Produce"/> numbers it, or zero.</param>
[Fact(Combine.Any)] public readonly partial record struct ResultAlong(Ref<Partition> In, Time At, int Number, int Item, Ref<Node> Result, Landing Goes, bool IsFinal, int Folds);

[Stage(
    Reads = [
        typeof(Partition), typeof(DividedRule), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(byte), typeof(TableColumn),
        typeof(FactIn), typeof(CoveredBy), typeof(Slot), typeof(IsTabled), typeof(TabledBy), typeof(ClassedBy), typeof(IsReadAfter), typeof(Chosen)])]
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

    // A row loop that writes into more columns than a core has of ways in its first cache, of buffers for lines on their way and of places for
    // pages in its TLB misses on every store. What carries nothing is cut into loops of about ten columns, one after another, in the order of
    // the results, so that those of one rule, which share the most, stay together. A shared value is computed once in each loop that needs it.
    // How many columns a loop writes is measured, see Chosen.
    [Rule]
    static Facts<ColumnsBefore> Before(Table<Inside> parts, Table<Inside> others, Table<TableColumn> columns) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Solved && part.Part.Kind == NodeKind.Result
        join other in others.Rows on part.Of equals other.Of
        where other.Part.Kind == NodeKind.Result && other.Place < part.Place
        from output in other.Part.Second
        from fact in output.Declared
        join column in columns.Rows on fact equals column.Table
        select new ColumnsBefore(part.Part, 1);

    [Rule]
    static Facts<GivenIn> Groups(Table<Inside> parts, Table<Chosen> measured) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Solved && part.Part.Kind == NodeKind.Result
        join chosen in measured.Rows on Target.Cpu equals chosen.Target
        select new GivenIn(part.Part, part.Of.Carries ? 0 : (int)part.Part.ColumnsBefore / Math.Max(chosen.ColumnsPerLoop, 1));

    [Rule]
    static Facts<NumberInGroup> Numbers(Table<Inside> parts, Table<Inside> others) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Solved && part.Part.Kind == NodeKind.Result
        join other in others.Rows on part.Of equals other.Of
        where other.Part.Kind == NodeKind.Result && other.Place < part.Place && (other.Part.GivenIn ?? 0) == (part.Part.GivenIn ?? 0)
        select new NumberInGroup(part.Part, 1);

    [Rule]
    static Facts<AlongGroup> First(Table<DividedRule> rules) =>
        from one in rules.Rows where one.In.Target == Target.Cpu && one.Rule.Root.Kind == NodeKind.Solved select new AlongGroup(one.In, one.Step, one.Rule.Root, 0);

    [Rule]
    static Facts<AlongGroup> Further(Table<DividedRule> rules, Table<Inside> parts) =>
        from one in rules.Rows
        where one.In.Target == Target.Cpu && one.Rule.Root.Kind == NodeKind.Solved
        join part in parts.Rows on one.Rule.Root equals part.Of
        where part.Part.Kind == NodeKind.Result
        select new AlongGroup(one.In, one.Step, one.Rule.Root, part.Part.GivenIn ?? 0);

    [Rule]
    static Facts<GoingAlong> Along(Table<AlongGroup> groups) =>
        from one in groups
        from rows in one.Solved.First
        from table in rows.Kind == NodeKind.Scan ? rows.Declared : rows.First is { } owner ? owner.Declared : null
        select new GoingAlong(one.In, new Time(one.Step, Times.Of(one.Solved.Number, one.Group), 0), one.Solved, table);

    // Where results go.

    [Rule]
    static Facts<ResultAlong> Written(Table<GoingAlong> all, Table<Inside> parts) =>
        from one in all.Rows
        join part in parts.Rows on one.Solved equals part.Of
        where part.Part.Kind == NodeKind.Result
        from output in part.Part.Second
        where output.Kind == NodeKind.WriteBytes && one.At.At == Times.Of(one.Solved.Number, part.Part.GivenIn ?? 0)
        select new ResultAlong(one.In, one.At, part.Place, (int)part.Part.NumberInGroup, part.Part, Landing.Bytes, false, 0);

    internal static bool IsAlways(Ref<Node>? condition) => condition is { } known && known.Kind == NodeKind.Const && known.Operator == 1;

    static Landing PlaceOf(Ref<FactIn> fact, bool isOwn, Ref<Node> result, int folds) =>
        fact.IsDirect || (fact.HasPlaces && !(isOwn && fact.IsOfOneRule)) ? (isOwn && fact.IsOfOneRule ? Landing.OwnPlace : Landing.Place)
        : isOwn && folds == 0 && IsAlways(result.First) ? Landing.Every : Landing.Next;

    // Rows that are only added up are folded where they are made (CANOPY.md 8.4, tables exist only when needed): each core keeps one row
    // for each key that it has met, as long as they are few, and so writes no column as long as the rows. So a rule that leaves none out
    // puts them one after another and not each at the place of its row.
    static int FoldsOf(Ref<Declared> table) => Routing.IsKeyedByValues(table) ? Routing.FoldOf(table) : 0;

    [Rule]
    static Facts<ResultAlong> Made(Table<GoingAlong> all, Table<Inside> parts, Table<FactIn> facts, Table<Inside> columns) =>
        from one in all.Rows
        join part in parts.Rows on one.Solved equals part.Of
        where part.Part.Kind == NodeKind.Result && one.At.At == Times.Of(one.Solved.Number, part.Part.GivenIn ?? 0)
        from output in part.Part.Second
        from table in output.Declared
        join fact in facts.Rows on new { one.In, Fact = table } equals new { fact.In, fact.Fact }
        join column in columns.Rows on new { Of = output, Place = 0 } equals new { column.Of, column.Place }
        let isOwn = one.Solved.RowOfAll == column.Part
        let folds = FoldsOf(table)
        let goes = PlaceOf(fact, isOwn, part.Part, folds)
        select new ResultAlong(
            one.In, one.At, part.Place, (int)part.Part.NumberInGroup, part.Part, goes, isOwn && fact.IsOfOneRule && table.Combine != Combining.Union, goes == Landing.Next ? folds : 0);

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
        6 => Hand.Number((int)one.Solved.TotalsOf),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<Argument> Given(Table<GoingAlong> all) =>
        from one in all.Rows
        from slot in one.In.Slots.Part(0, 7).Rows
        select new Argument(one.In, one.At, Parameter.AlongKernel + slot.Number, 0, 0, 0, ArgumentOf(one, slot.Number), null);

    // For a state that a table finds: the column that the table is for, and the column for what it is before each row.

    [Rule]
    static Facts<Argument> ClassOfTable(Table<GoingAlong> all, Table<TabledBy> tabled) =>
        from one in all.Rows
        join found in tabled on one.Solved equals found.Solved
        select new Argument(one.In, one.At, Parameter.AlongClass, 0, 0, 0, Hand.Column(new Label(Parameter.TableColumn, found.Table.Number, Labels.PartOf(found.Column, 0))), null);

    // A table for classes of rows has a column of its own for them, which a kernel writes.
    [Rule]
    static Facts<Argument> ClassesOfTable(Table<GoingAlong> all, Table<ClassedBy> classed) =>
        from one in all.Rows
        join found in classed on one.Solved equals found.Solved
        select new Argument(one.In, one.At, Parameter.AlongClass, 0, 0, 0, Hand.NewColumn(Stored.Small), null);

    [Rule]
    static Facts<Argument> ClassKernel(Table<GoingAlong> all, Table<ClassedBy> classed) =>
        from one in all.Rows
        join found in classed on one.Solved equals found.Solved
        select new Argument(one.In, one.At, Parameter.AlongClassify, 0, 0, 0, Hand.Kernel(KernelForm.Classify, new Label(Parameter.AlongClassify, one.At.At, 0)), null);

    [Rule]
    static Facts<Argument> NoClassKernel(Table<GoingAlong> all, Table<TabledBy> tabled) =>
        from one in all.Rows
        join found in tabled on one.Solved equals found.Solved
        select new Argument(one.In, one.At, Parameter.AlongClassify, 0, 0, 0, Hand.Number(-1), null);

    [Rule]
    static Facts<Argument> BeforeOfTable(Table<GoingAlong> all) =>
        from one in all.Rows
        where one.Solved.IsTabled
        select new Argument(one.In, one.At, Parameter.AlongBefore, 0, 0, 0, Hand.NewColumn(Stored.Small), null);

    /// <summary>What the state is after each row has a column too if anything asks.</summary>
    [Rule]
    static Facts<Argument> AfterOfTable(Table<GoingAlong> all) =>
        from one in all.Rows
        where one.Solved.IsTabled
        select new Argument(one.In, one.At, Parameter.AlongAfter, 0, 0, 0, one.Solved.IsReadAfter ? Hand.NewColumn(Stored.Small) : Hand.Number(-1), null);

    [Rule]
    static Facts<Argument> NoTable(Table<GoingAlong> all) =>
        from one in all.Rows
        where !one.Solved.IsTabled
        from slot in one.In.Slots.Part(0, 4).Rows
        select new Argument(one.In, one.At, Parameter.AlongClass + slot.Number, 0, 0, 0, Hand.Number(-1), null);

    /// <summary>The rows of the table that a solution goes through.</summary>
    internal static Label RowsThrough(Ref<Node> solved) => solved.RowOfAll is { } row && row.Type is { } type && type.Declared is { } table ? new Label(Parameter.TableRows, table.Number, 0) : Labels.One();

    /// <summary>A field of what the command is told of a result: its row count, its columns, its bytes, and how many rows have one if all have.</summary>
    static Handed FieldOf(Ref<ResultAlong> one, Label rows, int field) => field switch
    {
        0 => new Handed(Giving.Record, Labels.One(), Stored.Narrow, 0),
        1 => Hand.NewCount(),
        2 => new Handed(Giving.List, Labels.One(), Stored.Narrow, 0),
        3 => one.Goes == Landing.Bytes ? Hand.NewColumn(Stored.Text) : Hand.Number(-1),
        // Only where it holds, so that a command without it is as before.
        5 => one.Folds != 0 || one.Goes == Landing.Every ? Hand.Number(one.Folds) : Hand.Nothing(),
        6 => one.Goes == Landing.Every ? Hand.Flag(true) : Hand.Nothing(),
        _ => one.Goes is Landing.Place or Landing.OwnPlace ? Hand.Count(Labels.One()) : one.Goes == Landing.Every ? Hand.Count(rows) : Hand.Number(-1),
    };

    [Rule]
    static Facts<Argument> Results(Table<GoingAlong> all, Table<ResultAlong> results) =>
        from one in all.Rows
        join result in results.Rows on new { one.In, one.At } equals new { result.In, result.At }
        from slot in one.In.Slots.Part(0, 7).Rows
        let value = FieldOf(result, RowsThrough(one.Solved), slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(one.In, one.At, Parameter.AlongResults, result.Item, slot.Number, 0, value, null);

    [Rule]
    static Facts<Argument> Columns(Table<ResultAlong> results, Table<TableColumn> columns) =>
        from one in results.Rows
        where one.Goes is Landing.Next or Landing.Every
        from output in one.Result.Second
        from fact in output.Declared
        join column in columns.Rows on fact equals column.Table
        select new Argument(one.In, one.At, Parameter.AlongResults, one.Item, 2, Labels.PartOf(column.Column, column.Leaf), Hand.NewColumn(column.As), null);

    [Rule]
    static Facts<ChangesPlaces> Changed(Table<ResultAlong> results) =>
        from one in results.Rows
        where one.Goes is Landing.Place or Landing.OwnPlace
        from output in one.Result.Second
        from fact in output.Declared
        select new ChangesPlaces(one.In, one.At, Parameter.AlongChanges, one.Item, fact);

    // What its kernels do.

    [Rule]
    static Facts<Doing> Whole(Table<GoingAlong> all) => from one in all select new Doing(one.In, new Label(Parameter.AlongKernel, one.At.At, 0), -1, Task.Carry, one.Solved, 0);

    [Rule]
    static Facts<Doing> Measured(Table<GoingAlong> all) => from one in all where one.Solved.Carries select new Doing(one.In, new Label(Parameter.AlongMeasure, one.At.At, 0), -1, Task.Carry, one.Solved, 0);

    [Rule]
    static Facts<Doing> Classified(Table<GoingAlong> all, Table<ClassedBy> classed) =>
        from one in all.Rows join found in classed on one.Solved equals found.Solved select new Doing(one.In, new Label(Parameter.AlongClassify, one.At.At, 0), -1, Task.Carry, one.Solved, 0);
}
