using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Parallel;

namespace Canopy.Compiler.Rules;

// Nested facts, whose rows refer to rows of their own table. A repeat finds them in any order. At its end each row gets its final place: by how
// deep it is nested, and then by its columns. Rows of one depth refer only to rows that are nested less deep, whose places are known by then.

/// <summary>That a repeat makes a fact.</summary>
[Fact(Combine.Union)] public readonly partial record struct GrownIn(Ref<Together> In, Ref<Declared> Fact);

/// <summary>How deep rows of the facts of a repeat may be nested, if any are.</summary>
[Fact(Combine.Max)] public readonly partial record struct DeepestIn(Ref<Together> In, int Nesting);

/// <summary>That rows of a repeat refer to nested rows that were made before it, so that there may be depths that none of its rows has.</summary>
[Fact(Combine.Max)] public readonly partial record struct DepthsSkipped(Ref<Together> In, int Is);

/// <summary>A column or a row count that a body reads which is not about a node of the plan. They come in the order of their places.</summary>
[Fact(Combine.Any)] public readonly partial record struct HandedTo(Ref<Partition> In, Label Body, int Place, Label Is);

/// <summary>A nested fact, or one of the same repeat that may refer to nested ones, for the end of its repeat.</summary>
[Fact(Combine.Any)] public readonly partial record struct Unfolded(Ref<Partition> In, int Step, Ref<GrownFact> Fact, bool IsNested);

[Stage(
    Reads = [
        typeof(Partition), typeof(DividedRepeat), typeof(GrownFact), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(TableColumn),
        typeof(Slot), typeof(FirstOutput), typeof(GrownIn), typeof(DeepestIn)])]
public static class Unfolding
{
    // The places of the commands. Those with a phase from 16 on are in the loop over depths, one after another for all facts.

    const int Filled = 10, LoopPhase = 11, InOrder = 12, Remapped = 13, Flagged = 16, Ends = 17, Taken = 18, RemappedInLoop = 19, Ordered = 20, Deeper = 21;

    static int LoopAt() => Times.AfterNodes(LoopPhase, 0, 0);

    static Time TimeOf(int step, bool isInLoop, int place) => isInLoop ? new(step, LoopAt(), place) : new(step, place, 0);

    static int At(int phase, Ref<GrownFact> fact, int number) => Times.AfterNodes(phase, fact.Number, number);

    /// <summary>The place of the depth in a list of all columns of a nested fact. It comes last.</summary>
    internal const int DepthPart = 1 << 20;

    [Rule]
    static Facts<Unfolded> Facts(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows from fact in repeat.Grows.Rows where fact.In.DeepestIn is not null && !fact.IsHelper select new Unfolded(repeat.In, repeat.Step, fact, fact.Fact.Nesting > 0);

    [Rule]
    static Facts<DepthsSkipped> Skipped(Table<Unfolded> facts, Table<TableColumn> columns) =>
        from one in facts.Rows
        where one.IsNested
        join column in columns.Rows on one.Fact.Fact equals column.Table
        where column.Table.Columns.At(column.Column) is { } field && TableOf(field.Type) is { } table && table.Nesting > 0 && !one.Fact.In.GrownIn.Contains(table)
        select new DepthsSkipped(one.Fact.In, 1);

    static Label Places(Ref<GrownFact> fact) => new(Parameter.ScatterResult, At(Filled, fact, 0), 0);

    /// <summary>How many rows have their places, and the depth whose rows get theirs now.</summary>
    static Label Placed(Ref<GrownFact> fact) => new(Parameter.Total, At(Filled, fact, 1), 0);

    static Label DepthNow(int step) => new(Parameter.Total, LoopAt(), step);

    static Label Kept(Ref<GrownFact> fact) => new(Parameter.KeepKept, At(Flagged, fact, 1), 0);

    static Label Known(Ref<GrownFact> fact, int part) => Repeating.Made(fact, Parameter.MergeKnown, part);

    static Label KnownRows(Ref<GrownFact> fact) => Repeating.Made(fact, Parameter.MergeKnownRows, 0);

    // References to nested rows.

    /// <summary>The nested table of the same repeat that a column refers to a row of.</summary>
    static Ref<Declared>? RefersTo(Ref<GrownFact> fact, Ref<TableColumn> column) =>
        column.Table.Columns.At(column.Column) is { } field && TableOf(field.Type) is { } table && table.Nesting > 0 && fact.In.GrownIn.Contains(table) ? table : null;

    static Ref<Declared>? TableOf(Ref<Typed> type) =>
        type.Form == TypeForm.Ref ? type.Declared : type.Form == TypeForm.Optional && type.Of is { } inside && inside.Form == TypeForm.Ref ? inside.Declared : null;

    static int RemapAt(Ref<GrownFact> fact, int column, bool isInLoop) => Times.AfterNodes(isInLoop ? RemappedInLoop : Remapped, fact.Number * 64 + column, 0);

    /// <summary>A column before references in it become final: of the rows of one depth, or of all.</summary>
    static Label Before(Ref<GrownFact> fact, int part, bool isInLoop) =>
        isInLoop ? new(Parameter.TakeTo, At(Taken, fact, 0), part)
        : fact.Fact.Nesting > 0 ? new(Parameter.TakeTo, At(InOrder, fact, 1), part) : new(Parameter.ConcatTo, Repeating.ConcatAt(fact, 3), part);

    static Label Final(Ref<GrownFact> fact, Ref<TableColumn> column, bool isInLoop) =>
        RefersTo(fact, column) is not null ? new(Parameter.ApplyWrites, RemapAt(fact, column.Column, isInLoop), 1) : Before(fact, Labels.PartOf(column.Column, column.Leaf), isInLoop);

    static Label RowsOf(Ref<GrownFact> fact, bool isInLoop) =>
        isInLoop ? Kept(fact) : fact.Fact.Nesting > 0 ? KnownRows(fact) : new(Parameter.ConcatTotal, Repeating.ConcatAt(fact, 3), 0);

    [Rule]
    static Facts<Running> Remaps(Table<Unfolded> facts, Table<TableColumn> columns) =>
        from one in facts.Rows
        join column in columns.Rows on one.Fact.Fact equals column.Table
        where RefersTo(one.Fact, column) is not null
        from output in one.Fact.FirstOutput
        from slot in one.In.Slots.Part(0, one.IsNested ? 2 : 1).Rows
        let place = RemapAt(one.Fact, column.Column, slot.Number > 0)
        select new Running(
            one.In, TimeOf(one.Step, slot.Number > 0, place), 0, CommandKind.Apply, KernelForm.Each, Routing.BodyAt(place), RowsOf(one.Fact, slot.Number > 0), null, null, output, Purpose.FinalPlace, output, 0);

    [Rule]
    static Facts<HandedTo> RemapsFrom(Table<Unfolded> facts, Table<TableColumn> columns, Table<GrownFact> grown) =>
        from one in facts.Rows
        join column in columns.Rows on one.Fact.Fact equals column.Table
        from table in RefersTo(one.Fact, column)
        join other in grown.Rows on new { one.Fact.In, Fact = table } equals new { other.In, other.Fact }
        from slot in one.In.Slots.Part(0, one.IsNested ? 2 : 1).Rows
        from which in one.In.Slots.Part(0, 2).Rows
        select new HandedTo(
            one.In, Routing.BodyAt(RemapAt(one.Fact, column.Column, slot.Number > 0)), which.Number, which.Number == 0 ? Before(one.Fact, Labels.PartOf(column.Column, column.Leaf), slot.Number > 0) : Places(other));

    // Kernels that make one column, or the words of a fact: which rows are of this depth, their order, and what place each of them gets.

    [Rule]
    static Facts<Running> Columns(Table<Unfolded> facts) =>
        from one in facts.Rows
        where one.IsNested
        from output in one.Fact.FirstOutput
        from slot in one.In.Slots.Part(0, 3).Rows
        let place = slot.Number == 0 ? At(Flagged, one.Fact, 0) : At(Ordered, one.Fact, slot.Number == 1 ? 0 : 3)
        select new Running(
            one.In, TimeOf(one.Step, true, place), 0, CommandKind.Apply, KernelForm.Each, Routing.BodyAt(place), slot.Number == 0 ? KnownRows(one.Fact) : Kept(one.Fact), null, null, output,
            slot.Number switch { 0 => Purpose.IsAtDepth, 1 => Purpose.FactWords, _ => Purpose.NextPlace }, output, 0);

    [Rule]
    static Facts<HandedTo> ColumnsFrom(Table<Unfolded> facts) =>
        from one in facts.Rows
        where one.IsNested
        from slot in one.In.Slots.Part(0, 3).Rows
        select new HandedTo(
            one.In, Routing.BodyAt(slot.Number < 2 ? At(Flagged, one.Fact, 0) : At(Ordered, one.Fact, 3)), slot.Number, slot.Number switch { 0 => Known(one.Fact, DepthPart), 1 => DepthNow(one.Step), _ => Placed(one.Fact) });

    [Rule]
    static Facts<HandedTo> WordsFrom(Table<Unfolded> facts, Table<TableColumn> columns) =>
        from one in facts.Rows
        where one.IsNested
        join column in columns.Rows on one.Fact.Fact equals column.Table
        select new HandedTo(one.In, Routing.BodyAt(At(Ordered, one.Fact, 0)), Labels.PartOf(column.Column, column.Leaf), Final(one.Fact, column, true));

    // Where depths may be skipped, how many rows are as deep as the kernels go now or deeper, which the loop ends at none of.

    static Label LeftNow(Ref<GrownFact> fact) => new(Parameter.KeepKept, At(Flagged, fact, 3), 0);

    [Rule]
    static Facts<Running> StillLeft(Table<Unfolded> facts) =>
        from one in facts.Rows
        where one.IsNested && one.Fact.In.DepthsSkipped is not null
        from output in one.Fact.FirstOutput
        let place = At(Flagged, one.Fact, 2)
        select new Running(one.In, TimeOf(one.Step, true, place), 0, CommandKind.Apply, KernelForm.Each, Routing.BodyAt(place), KnownRows(one.Fact), null, null, output, Purpose.IsLeft, output, 0);

    [Rule]
    static Facts<HandedTo> StillLeftFrom(Table<Unfolded> facts) =>
        from one in facts.Rows
        where one.IsNested && one.Fact.In.DepthsSkipped is not null
        from slot in one.In.Slots.Part(0, 2).Rows
        select new HandedTo(one.In, Routing.BodyAt(At(Flagged, one.Fact, 2)), slot.Number, slot.Number == 0 ? Known(one.Fact, DepthPart) : DepthNow(one.Step));

    [Rule]
    static Facts<Command> LeftCounted(Table<Unfolded> facts) =>
        from one in facts.Rows
        where one.IsNested && one.Fact.In.DepthsSkipped is not null
        select new Command(one.In, TimeOf(one.Step, true, At(Flagged, one.Fact, 3)), CommandKind.Keep, null);

    [Rule]
    static Facts<Argument> LeftCountedOf(Table<Unfolded> facts) =>
        from one in facts.Rows
        where one.IsNested && one.Fact.In.DepthsSkipped is not null
        from slot in one.In.Slots.Part(0, 4).Rows
        select new Argument(
            one.In, TimeOf(one.Step, true, At(Flagged, one.Fact, 3)), (Parameter)((int)Parameter.KeepFlags + slot.Number), 0, 0, 0,
            slot.Number switch { 0 => Hand.Column(new Label(Parameter.ApplyWrites, At(Flagged, one.Fact, 2), 1)), 1 => Hand.Count(KnownRows(one.Fact)), 2 => Hand.NewCount(), _ => Hand.NewColumn(Stored.Narrow) }, null);

    // Commands without kernels, for each nested fact.

    /// <summary>One of them.</summary>
    static CommandKind KindOf(int which) => which switch
    {
        0 or 4 or 6 => CommandKind.Scatter,
        1 => CommandKind.Keep,
        2 or 3 or 7 => CommandKind.Take,
        5 => CommandKind.Tally,
        _ => CommandKind.Sort,
    };

    const int Several = 9;

    static Time TimeOf(int step, Ref<GrownFact> fact, int which) => which switch
    {
        0 => TimeOf(step, false, At(Filled, fact, 0)),
        1 => TimeOf(step, true, At(Flagged, fact, 1)),
        2 => TimeOf(step, true, At(Taken, fact, 0)),
        3 => TimeOf(step, true, At(Ordered, fact, 2)),
        4 => TimeOf(step, true, At(Ordered, fact, 4)),
        5 => TimeOf(step, true, At(Ordered, fact, 5)),
        6 => TimeOf(step, false, At(InOrder, fact, 0)),
        7 => TimeOf(step, false, At(InOrder, fact, 1)),
        _ => TimeOf(step, true, At(Ordered, fact, 1)),
    };

    /// <summary>What scatters are given: at first no row has a place, then those of one depth get theirs, and in the end each place gets its row.</summary>
    static Handed OfScatter(Ref<GrownFact> fact, int which, int number) => number switch
    {
        0 => which == 0 ? Hand.Column(Labels.RowNumber()) : which == 4 ? Hand.Column(new Label(Parameter.TakeTo, At(Ordered, fact, 2), 1)) : Hand.Column(Places(fact)),
        1 => which == 4 ? Hand.Column(new Label(Parameter.ApplyWrites, At(Ordered, fact, 3), 1)) : Hand.Column(Labels.RowNumber()),
        2 => Hand.Count(which == 0 ? Labels.Never() : which == 4 ? Kept(fact) : KnownRows(fact)),
        3 => Hand.Count(KnownRows(fact)),
        4 => which == 4 ? Hand.Column(Places(fact)) : Hand.NewColumn(Stored.Narrow),
        _ => which == 4 ? Hand.Said(Giving.Null) : Hand.Number(which == 0 ? -1 : 0),
    };

    /// <summary>What all are given, but for lists.</summary>
    static Handed ArgumentOf(Ref<GrownFact> fact, int which, int number) => KindOf(which) switch
    {
        CommandKind.Scatter => OfScatter(fact, which, number),
        CommandKind.Keep => number switch
        {
            0 => Hand.Column(new Label(Parameter.ApplyWrites, At(Flagged, fact, 0), 1)),
            1 => Hand.Count(KnownRows(fact)),
            2 => Hand.NewCount(),
            3 => Hand.NewColumn(Stored.Narrow),
            _ => Hand.Nothing(),
        },
        CommandKind.Take => number switch
        {
            0 => Hand.Column(which switch
            {
                2 => new Label(Parameter.KeepIndex, At(Flagged, fact, 1), 0),
                3 => new Label(Parameter.SortOrder, At(Ordered, fact, 1), 0),
                _ => new Label(Parameter.ScatterResult, At(InOrder, fact, 0), 0),
            }),
            1 => Hand.Count(which == 7 ? KnownRows(fact) : Kept(fact)),
            _ => Hand.Nothing(),
        },
        CommandKind.Tally => number switch { 0 => Hand.Count(Placed(fact)), 1 => Hand.Count(Kept(fact)), _ => Hand.Nothing() },
        _ => number switch { 1 => Hand.Count(Kept(fact)), 2 => Hand.NewColumn(Stored.Narrow), _ => Hand.Nothing() },
    };

    [Rule]
    static Facts<Command> Commands(Table<Unfolded> facts) =>
        from one in facts.Rows
        where one.IsNested
        from slot in one.In.Slots.Part(0, Several).Rows
        select new Command(one.In, TimeOf(one.Step, one.Fact, slot.Number), KindOf(slot.Number), null);

    [Rule]
    static Facts<Argument> Arguments(Table<Unfolded> facts) =>
        from one in facts.Rows
        where one.IsNested
        from which in one.In.Slots.Part(0, Several).Rows
        from slot in one.In.Slots.Part(0, 6).Rows
        let value = ArgumentOf(one.Fact, which.Number, slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(one.In, TimeOf(one.Step, one.Fact, which.Number), (Parameter)(32 * (int)KindOf(which.Number) + slot.Number), 0, 0, 0, value, null);

    // The columns of the rows of a depth, and in the end those of all rows in their order. That has how deep they are too.
    [Rule]
    static Facts<Argument> ColumnsTaken(Table<Unfolded> facts, Table<TableColumn> columns) =>
        from one in facts.Rows
        where one.IsNested
        join column in columns.Rows on one.Fact.Fact equals column.Table
        from slot in one.In.Slots.Part(0, 4).Rows
        let part = Labels.PartOf(column.Column, column.Leaf)
        select new Argument(
            one.In, TimeOf(one.Step, one.Fact, slot.Number < 2 ? 2 : 7), (slot.Number & 1) == 0 ? Parameter.TakeFrom : Parameter.TakeTo, 0, 0, part,
            (slot.Number & 1) == 0 ? Hand.Column(Known(one.Fact, part)) : Hand.NewColumn(column.As), null);

    [Rule]
    static Facts<Argument> DepthsTaken(Table<Unfolded> facts) =>
        from one in facts.Rows
        where one.IsNested
        from slot in one.In.Slots.Part(0, 4).Rows
        let isDepth = slot.Number < 2
        select new Argument(
            one.In, TimeOf(one.Step, one.Fact, isDepth ? 7 : 3), (slot.Number & 1) == 0 ? Parameter.TakeFrom : Parameter.TakeTo, 0, 0, isDepth ? DepthPart : 1,
            (slot.Number & 1) == 1 ? Hand.NewColumn(Stored.Narrow) : Hand.Column(isDepth ? Known(one.Fact, DepthPart) : new Label(Parameter.KeepIndex, At(Flagged, one.Fact, 1), 0)), null);

    [Rule]
    static Facts<Argument> WordsOrdered(Table<Unfolded> facts, Table<TableColumn> columns) =>
        from one in facts.Rows
        where one.IsNested
        join column in columns.Rows on one.Fact.Fact equals column.Table
        from slot in one.In.Slots.Part(0, Repeating.WordsIn(column)).Rows
        from which in one.In.Slots.Part(0, 2).Rows
        let part = Repeating.WordAt(column, slot.Number)
        let words = At(Ordered, one.Fact, 0)
        select new Argument(
            one.In, which.Number == 0 ? TimeOf(one.Step, true, words) : TimeOf(one.Step, one.Fact, 8), which.Number == 0 ? Parameter.ApplyWrites : Parameter.SortWords, 0, 0, part,
            which.Number == 0 ? Hand.NewColumn(Stored.Narrow) : Hand.Column(new Label(Parameter.ApplyWrites, words, part)), null);

    // The loop over depths. A row is nested one deeper than some row that it refers to, so where there is none at a depth there are none below.
    // That is not so where a row may refer to one that was made before the repeat: then the loop ends when no row is left at this depth or below.

    [Rule]
    static Facts<Command> Loop(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows
        where repeat.Rules.DeepestIn is not null
        from slot in repeat.In.Slots.Part(0, 3).Rows
        select new Command(
            repeat.In, new Time(repeat.Step, LoopAt(), slot.Number switch { 0 => 0, 1 => Times.AfterNodes(Ends, 0, 0), _ => Times.AfterNodes(Deeper, 0, 0) }),
            slot.Number switch { 0 => CommandKind.Loop, 1 => CommandKind.Break, _ => CommandKind.Tally }, null);

    [Rule]
    static Facts<Argument> OfLoop(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows
        from deepest in repeat.Rules.DeepestIn
        from slot in repeat.In.Slots.Part(0, 4).Rows
        select new Argument(
            repeat.In, new Time(repeat.Step, LoopAt(), slot.Number < 2 ? 0 : Times.AfterNodes(Deeper, 0, 0)),
            slot.Number switch { 0 => Parameter.LoopLimit, 1 => Parameter.LoopRounds, 2 => Parameter.TallyTotal, _ => Parameter.TallyRows }, 0, 0, 0,
            slot.Number switch { 0 => Hand.Number(deepest + 1), 1 => Hand.Rounds(Rounds.Waits), 2 => Hand.Count(DepthNow(repeat.Step)), _ => Hand.Count(Labels.One()) }, null);

    [Rule]
    static Facts<Argument> Found(Table<Unfolded> facts) =>
        from one in facts.Rows
        where one.IsNested
        select new Argument(
            one.In, new Time(one.Step, LoopAt(), Times.AfterNodes(Ends, 0, 0)), Parameter.BreakCounts, 0, 0, one.Fact.Number + 1,
            Hand.Count(one.Fact.In.DepthsSkipped is null ? Kept(one.Fact) : LeftNow(one.Fact)), null);

    // What is left.

    [Rule]
    static Facts<MadeTable> Left(Table<Unfolded> facts) =>
        from one in facts.Rows select new MadeTable(one.In, one.Step, one.Fact, RowsOf(one.Fact, false), new Label(Parameter.Left, one.Fact.Number, 0), one.IsNested);

    [Rule]
    static Facts<AlsoCalled> ColumnsLeft(Table<Unfolded> facts, Table<TableColumn> columns) =>
        from one in facts.Rows
        join column in columns.Rows on one.Fact.Fact equals column.Table
        select new AlsoCalled(one.In, new Label(Parameter.Left, one.Fact.Number, Labels.PartOf(column.Column, column.Leaf)), Final(one.Fact, column, false));

    [Rule]
    static Facts<AlsoCalled> DepthsLeft(Table<Unfolded> facts) =>
        from one in facts.Rows where one.IsNested select new AlsoCalled(one.In, new Label(Parameter.Left, one.Fact.Number, DepthPart), new Label(Parameter.TakeTo, At(InOrder, one.Fact, 1), DepthPart));
}
