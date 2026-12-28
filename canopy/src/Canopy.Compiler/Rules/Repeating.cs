using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Parallel;

namespace Canopy.Compiler.Rules;

// Repeats. Each fact is a table that only gets longer, so a row keeps its number. Each round first adds what is new among the last one's
// candidates. Then each rule runs once for each place where it reads a growing fact, with only what is new there. When nothing was new, the
// repeat is finished.

/// <summary>How many words a key of a fact has, and how many its value or a set's member.</summary>
[Fact(Combine.Sum)] public readonly partial record struct KeyWordsOf(Ref<Declared> Fact, long Number);

[Fact(Combine.Sum)] public readonly partial record struct ValueWordsOf(Ref<Declared> Fact, long Number);

/// <summary>An output that makes a growing fact, the first one.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstOutput(Ref<GrownFact> Fact, Ref<Node> Output);

/// <summary>A command that adds what is new to the table of a fact.</summary>
/// <param name="IsLater">Whether it is in the loop. Before that a first one makes the table, which is empty then.</param>
[Fact(Combine.Any)] public readonly partial record struct Merging(Ref<Partition> In, Time At, Ref<GrownFact> Fact, bool IsLater);

/// <summary>A rule from what it begins with on: something new in a round, or all of its rows.</summary>
/// <param name="Loop">The place of the loop that it is in, or 0 before that.</param>
/// <param name="Drive">Its number, for the places of its commands.</param>
[Fact(Combine.Any)] public readonly partial record struct Driving(Ref<Partition> In, int Step, int Loop, Ref<Node> Read, Ref<Node> Leaf, int Drive);

/// <summary>On a graphics card, the last step that goes over others, if their rows are found one after another.</summary>
[Fact(Combine.Only)] public readonly partial record struct WalksLast(Ref<Driving> Of, Ref<Node> Step);

[Fact(Combine.Any)] public readonly partial record struct GoesOverSome(Ref<Driving> Of);

/// <summary>What one kernel does of that.</summary>
/// <param name="End">The step before which it ends, or the rule itself for the last one.</param>
/// <param name="Over">The number of the last thing before that goes over others, whose rows it goes over. -1 for the first one, which goes over what is new.</param>
[Fact(Combine.Any)] public readonly partial record struct Stretch(Ref<Driving> Of, Ref<Node> End, int Over);

/// <summary>That a rule from one read on may leave out rows after the last step that goes over others.</summary>
[Fact(Combine.Any)] public readonly partial record struct TestsAtEnd(Ref<Driving> Of);

/// <summary>The table that a repeat leaves.</summary>
/// <param name="First">The label of its columns, but for the part.</param>
/// <param name="IsInOrder">Whether its rows are in order and different.</param>
[Fact(Combine.Any)] public readonly partial record struct MadeTable(Ref<Partition> In, int Step, Ref<GrownFact> Fact, Label Rows, Label First, bool IsInOrder);

[Stage(
    Reads = [
        typeof(Partition), typeof(DividedRepeat), typeof(GrownFact), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(TypeColumn),
        typeof(TableColumn), typeof(Slot), typeof(MeetsSome), typeof(MeetsSomeOfFirst), typeof(Seek), typeof(WordsOfSide), typeof(IsLookedFor), typeof(IsStored), typeof(IsInForeign), typeof(IsOnlyGoneThrough), typeof(IsGrowingSet), typeof(DeepestIn), typeof(RoundRepeat), typeof(IsWithoutLoop), typeof(FlowRepeat),
        typeof(RouteOf), typeof(RouteFrom), typeof(GrownOf), typeof(StillGrows), typeof(BeginsAnew), typeof(BeginsAt), typeof(ReferenceList), typeof(DriveOf), typeof(ComesFrom), typeof(ComesFromSecond), typeof(OverBefore), typeof(NeedsFacts)])]
public static class Repeating
{
    // The commands of a repeat, in their order.

    /// <summary>
    /// The loop is after everything that is made before it, and before everything that is made of what it finds. What repeats at once makes is named
    /// by it, so each repeat has a place of its own.
    /// </summary>
    internal static int Loop(int step) => Times.AfterNodes(4, step, 0);

    const int Depths = 0, Checks = 1, Fails = 2, Words = 3, Merges = 4;

    /// <summary>The place of a command that prepares or does a merge.</summary>
    static int PlaceOf(Ref<GrownFact> fact, bool isLater, int number) => Times.BeforeNodes(isLater ? 4 : 1, fact.Number, number);

    static Time TimeOf(int step, bool isLater, int place) => isLater ? new(step, Loop(step), place) : new(step, place, 0);

    /// <summary>The same for whoever takes over what rules say, by the number of a fact.</summary>
    internal static int MergedAt(int fact) => Times.BeforeNodes(1, fact, Merges);

    internal static int CandidatesAt(int fact) => Times.AfterNodes(1, fact, 0);

    /// <summary>A column or a row count that the first merge of a fact makes.</summary>
    internal static Label Made(Ref<GrownFact> fact, Parameter parameter, int part) => new(parameter, PlaceOf(fact, false, Merges), part);

    /// <summary>The place of the command that puts all candidates of a fact together: at first none, then those from before the loop, and those of each round.</summary>
    static int NoCandidates(Ref<GrownFact> fact) => Times.BeforeNodes(0, fact.Number, 0);

    static int Candidates(Ref<GrownFact> fact) => Times.AfterNodes(1, fact.Number, 0);

    static int CandidatesOfRound(Ref<GrownFact> fact) => Times.AfterNodes(8, fact.Number, 0);

    [Rule]
    static Facts<Merging> Merge(Table<RoundRepeat> repeats) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        from slot in repeat.In.Slots.Part(0, 2).Rows
        select new Merging(repeat.In, TimeOf(repeat.Step, slot.Number > 0, PlaceOf(fact, slot.Number > 0, Merges)), fact, slot.Number > 0);

    [Rule] static Facts<FirstOutput> Outputs(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Emit from fact in node.GrownOf select new FirstOutput(fact, node);

    // The words of candidates.

    static int CandidatesOf(Ref<Merging> merge) => merge.IsLater ? Candidates(merge.Fact) : NoCandidates(merge.Fact);

    static Label RowsOf(Ref<Merging> merge) => merge.IsLater ? new(Parameter.ConcatTotal, Candidates(merge.Fact), 0) : Labels.Never();

    static int WordsFor(Ref<Merging> merge) => PlaceOf(merge.Fact, merge.IsLater, Words);

    /// <summary>The kernel that makes the words of what the first merge of a fact adds, which does it for claimed rows too.</summary>
    internal static Label WordsAtFirst(Ref<GrownFact> fact) => Routing.BodyAt(PlaceOf(fact, false, Words));

    [Rule]
    static Facts<Running> WordsGiven(Table<Merging> merges) =>
        from merge in merges.Rows
        from output in merge.Fact.FirstOutput
        let place = WordsFor(merge)
        select new Running(
            merge.In, TimeOf(merge.At.Step, merge.IsLater, place), 0, CommandKind.Apply, KernelForm.Each, Routing.BodyAt(place), RowsOf(merge), null, null, output, Purpose.FactWords, output, 0);

    [Rule]
    static Facts<HandedTo> WordsFrom(Table<Merging> merges, Table<TableColumn> columns) =>
        from merge in merges.Rows
        join column in columns.Rows on merge.Fact.Fact equals column.Table
        from slot in merge.In.Slots.Part(0, merge.Fact.Fact.Nesting > 0 ? 2 : 1).Rows
        let part = Labels.PartOf(column.Column, column.Leaf)
        select new HandedTo(merge.In, Routing.BodyAt(slot.Number == 0 ? WordsFor(merge) : DepthsFor(merge)), part, new Label(Parameter.ConcatTo, CandidatesOf(merge), part));

    // How deep candidates of a nested fact are. On a graphics card a kernel looks whether any is too deep.

    static int DepthsFor(Ref<Merging> merge) => PlaceOf(merge.Fact, merge.IsLater, Depths);

    static Label DepthOf(Ref<Merging> merge) => new(Parameter.ApplyWrites, DepthsFor(merge), 1);

    [Rule]
    static Facts<Running> DepthsGiven(Table<Merging> merges) =>
        from merge in merges.Rows
        where merge.Fact.Fact.Nesting > 0
        from output in merge.Fact.FirstOutput
        let place = DepthsFor(merge)
        select new Running(
            merge.In, TimeOf(merge.At.Step, merge.IsLater, place), 0, CommandKind.Apply, KernelForm.Each, Routing.BodyAt(place), RowsOf(merge), null, null, output, Purpose.Depth, output, 0);

    [Rule]
    static Facts<Argument> DepthsMerged(Table<Merging> merges) =>
        from merge in merges.Rows
        where merge.Fact.Fact.Nesting > 0
        from slot in merge.In.Slots.Part(0, 2).Rows
        select new Argument(
            merge.In, merge.At, slot.Number == 0 ? Parameter.MergeFrom : Parameter.MergeKnown, 0, 0, Unfolding.DepthPart,
            slot.Number == 0 ? Hand.Column(DepthOf(merge)) : Own(merge, true, Parameter.MergeKnown, Unfolding.DepthPart), null);

    static Label ChecksFor(Ref<Merging> merge, int part) => new(Parameter.CountKernel, PlaceOf(merge.Fact, merge.IsLater, Checks), part);

    static bool IsChecked(Ref<Merging> merge) => IsCard(merge) && merge.Fact.Fact.Nesting > 0;

    [Rule]
    static Facts<Command> DepthsChecked(Table<Merging> merges) =>
        from merge in merges.Rows
        where IsChecked(merge)
        from slot in merge.In.Slots.Part(0, 2).Rows
        select new Command(merge.In, TimeOf(merge.At.Step, merge.IsLater, PlaceOf(merge.Fact, merge.IsLater, Checks + slot.Number)), slot.Number == 0 ? CommandKind.Count : CommandKind.MustEqual, null);

    static Handed ArgumentOfCheck(Ref<Merging> merge, int number) => number switch
    {
        0 => Hand.Kernel(KernelForm.Count, ChecksFor(merge, 0)),
        1 => Hand.Count(RowsOf(merge)),
        2 => Hand.ColumnsRead(),
        3 => Hand.CountsRead(),
        4 => Hand.NewColumn(Stored.Narrow),
        5 => Hand.NewCount(),
        6 => Hand.Count(Labels.Never()),
        7 => Hand.Count(new Label(Parameter.CountResults, PlaceOf(merge.Fact, merge.IsLater, Checks), 1)),
        _ => Hand.Said(Giving.TooDeep),
    };

    [Rule]
    static Facts<Argument> OfChecks(Table<Merging> merges) =>
        from merge in merges.Rows
        where IsChecked(merge)
        from slot in merge.In.Slots.Part(0, 9).Rows
        select new Argument(
            merge.In, TimeOf(merge.At.Step, merge.IsLater, PlaceOf(merge.Fact, merge.IsLater, slot.Number < 6 ? Checks : Fails)),
            slot.Number < 6 ? Parameter.CountKernel + slot.Number : Parameter.MustEqualExpected + (slot.Number - 6), 0, 0, slot.Number == 5 ? 1 : 0, ArgumentOfCheck(merge, slot.Number), merge.Fact.Fact);

    [Rule] static Facts<CountedPart> CheckedRows(Table<Merging> merges) => from merge in merges.Rows where IsChecked(merge) select new CountedPart(merge.In, ChecksFor(merge, 1), RowsOf(merge));

    [Rule]
    static Facts<Doing> IsTooDeep(Table<Merging> merges) =>
        from merge in merges.Rows where IsChecked(merge) from output in merge.Fact.FirstOutput select new Doing(merge.In, ChecksFor(merge, 1), 0, Task.GiveIsTooDeep, output, 0);

    [Rule] static Facts<HandedTo> CheckedFrom(Table<Merging> merges) => from merge in merges.Rows where IsChecked(merge) select new HandedTo(merge.In, ChecksFor(merge, 1), 0, DepthOf(merge));

    /// <summary>The place of a word in a list of all words of a fact.</summary>
    internal static int WordAt(Ref<TableColumn> column, int number) => (column.Column << 12) + 2 * column.Leaf + number + 1;

    internal static int WordsIn(Ref<TableColumn> column) => column.As == Stored.Wide ? 2 : 1;

    [Rule]
    static Facts<Argument> WordsWritten(Table<Merging> merges, Table<TableColumn> columns) =>
        from merge in merges.Rows
        join column in columns.Rows on merge.Fact.Fact equals column.Table
        from slot in merge.In.Slots.Part(0, WordsIn(column)).Rows
        select new Argument(
            merge.In, TimeOf(merge.At.Step, merge.IsLater, WordsFor(merge)), Parameter.ApplyWrites, 0, 0, WordAt(column, slot.Number), Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<KeyWordsOf> CountKeys(Table<TableColumn> columns) =>
        from column in columns.Rows where column.Table.IsFact && column.Column < column.Table.Keys select new KeyWordsOf(column.Table, WordsIn(column));

    [Rule]
    static Facts<ValueWordsOf> CountValues(Table<TableColumn> columns) =>
        from column in columns.Rows where column.Table.IsFact && column.Column >= column.Table.Keys select new ValueWordsOf(column.Table, WordsIn(column));

    // Merges.

    [Rule] static Facts<Command> AddsNew(Table<Merging> merges) => from merge in merges.Rows select new Command(merge.In, merge.At, CommandKind.Merge, null);

    /// <summary>The table whose rows facts are about, if their only key is that.</summary>
    internal static Ref<Declared>? AboutRowsOf(Ref<Declared> fact) => fact.Keys == 1 && fact.Columns.At(0) is { } key && key.Type.Form == TypeForm.Ref ? key.Type.Declared : null;

    static bool IsSet(Ref<Declared> fact) => fact.Combine == Combining.Union;

    static bool HasValue(Ref<Declared> fact) => fact.Keys < fact.Columns.Count;

    internal static GrownCombine CombineOf(Ref<Declared> fact) => fact.Combine switch
    {
        Combining.Union => GrownCombine.Union,
        Combining.Only => GrownCombine.Only,
        _ => !HasValue(fact) ? GrownCombine.None : fact.Combine is Combining.Any or Combining.Max ? GrownCombine.Largest : GrownCombine.Smallest,
    };

    /// <summary>A column of a growing table, which the first merge makes and the others change. -1 if it does not need it.</summary>
    static Handed Own(Ref<Merging> merge, bool isNeeded, Parameter parameter, int part) =>
        !isNeeded ? Hand.Column(Labels.RowNumber()) : merge.IsLater ? Hand.Column(Made(merge.Fact, parameter, part)) : Hand.NewColumn(Stored.Narrow);

    static Handed OwnCount(Ref<Merging> merge, Parameter parameter) => merge.IsLater ? Hand.Count(Made(merge.Fact, parameter, 0)) : Hand.NewCount();

    static bool IsCard(Ref<Merging> merge) => merge.In.Target != Target.Cpu;

    static Handed ArgumentOf(Ref<Merging> merge, Parameter parameter) => parameter switch
    {
        Parameter.MergeFact => Hand.Grown(merge.Fact.Number),
        Parameter.MergeKeyWords => Hand.Number((int)merge.Fact.Fact.KeyWordsOf),
        Parameter.MergeValueWords => Hand.Number((int)merge.Fact.Fact.ValueWordsOf),
        Parameter.MergeCombine => Hand.Combine(CombineOf(merge.Fact.Fact)),
        Parameter.MergeLimit => Hand.Number(merge.Fact.Fact.Limit),
        Parameter.MergeNesting => Hand.Number(merge.Fact.Fact.Nesting),
        Parameter.MergeKeyRows => AboutRowsOf(merge.Fact.Fact) is { } table ? Hand.Count(new Label(Parameter.TableRows, table.Number, 0)) : Hand.Column(Labels.RowNumber()),
        Parameter.MergeRows => Hand.Count(RowsOf(merge)),
        Parameter.MergeKnownRows or Parameter.MergeNewRows => OwnCount(merge, parameter),
        Parameter.MergeIndex => Own(merge, AboutRowsOf(merge.Fact.Fact) is not null && !IsSet(merge.Fact.Fact), parameter, 0),
        Parameter.MergeFirst or Parameter.MergeCount or Parameter.MergeNext => Own(merge, AboutRowsOf(merge.Fact.Fact) is not null && IsSet(merge.Fact.Fact), parameter, 0),
        Parameter.MergeNew => Own(merge, true, parameter, 0),
        Parameter.MergeChangedRows => AboutRowsOf(merge.Fact.Fact) is not null ? OwnCount(merge, parameter) : Hand.Number(0),
        Parameter.MergeChanged => Own(merge, AboutRowsOf(merge.Fact.Fact) is not null, parameter, 0),
        Parameter.MergeProblem => Hand.Said(Giving.TwoValues),
        Parameter.MergeTooDeep => Hand.Said(Giving.TooDeep),
        Parameter.MergeSlots => Own(merge, IsCard(merge) && (AboutRowsOf(merge.Fact.Fact) is null || IsSet(merge.Fact.Fact)), parameter, 0),
        Parameter.MergeStamps => Own(merge, IsCard(merge) && AboutRowsOf(merge.Fact.Fact) is not null && IsSet(merge.Fact.Fact), parameter, 0),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<Argument> Merged(Table<Merging> merges) =>
        from merge in merges.Rows
        from slot in merge.In.Slots.Part(0, 25).Rows
        let value = ArgumentOf(merge, Parameter.MergeFact + slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(merge.In, merge.At, Parameter.MergeFact + slot.Number, 0, 0, 0, value, merge.Fact.Fact);

    [Rule]
    static Facts<Argument> MergedColumns(Table<Merging> merges, Table<TableColumn> columns) =>
        from merge in merges.Rows
        join column in columns.Rows on merge.Fact.Fact equals column.Table
        from slot in merge.In.Slots.Part(0, 2).Rows
        let part = Labels.PartOf(column.Column, column.Leaf)
        select new Argument(
            merge.In, merge.At, slot.Number == 0 ? Parameter.MergeFrom : Parameter.MergeKnown, 0, 0, part,
            slot.Number == 0 ? Hand.Column(new Label(Parameter.ConcatTo, CandidatesOf(merge), part))
            : merge.IsLater ? Hand.Column(Made(merge.Fact, Parameter.MergeKnown, part)) : Hand.NewColumn(column.As),
            null);

    // On a graphics card facts are found by the hash of their words, which are compared then. Those of a key that is a row need not be.
    [Rule]
    static Facts<Argument> MergedWords(Table<Merging> merges, Table<TableColumn> columns) =>
        from merge in merges.Rows
        join column in columns.Rows on merge.Fact.Fact equals column.Table
        from slot in merge.In.Slots.Part(0, WordsIn(column)).Rows
        from which in merge.In.Slots.Part(0, IsCard(merge) ? 2 : 1).Rows
        let part = WordAt(column, slot.Number)
        select new Argument(
            merge.In, merge.At, which.Number == 0 ? Parameter.MergeWords : Parameter.MergeHeld, 0, 0, part,
            which.Number == 0 ? Hand.Column(new Label(Parameter.ApplyWrites, WordsFor(merge), part))
            : Own(merge, IsSet(merge.Fact.Fact) || AboutRowsOf(merge.Fact.Fact) is null || column.Column >= merge.Fact.Fact.Keys, Parameter.MergeHeld, part),
            null);

    // Merging may have added rows that facts merged before can be about.

    static Time CoverAt(Ref<Merging> merge) => TimeOf(merge.At.Step, merge.IsLater, Times.BeforeNodes(merge.IsLater ? 5 : 2, merge.Fact.Number, 0));

    [Rule]
    static Facts<Command> Covers(Table<Merging> merges, Table<GrownFact> facts) =>
        from merge in merges.Rows
        from table in AboutRowsOf(merge.Fact.Fact)
        join fact in facts.Rows on new { merge.Fact.In, Fact = table } equals new { fact.In, fact.Fact }
        select new Command(merge.In, CoverAt(merge), CommandKind.Cover, null);

    /// <summary>The columns that find a fact by the row it is about.</summary>
    static Parameter FindsBy(bool isSet, int number) => !isSet ? Parameter.MergeIndex : number switch { 1 => Parameter.MergeFirst, 2 => Parameter.MergeCount, _ => Parameter.MergeStamps };

    [Rule]
    static Facts<Argument> Covered(Table<Merging> merges, Table<GrownFact> facts) =>
        from merge in merges.Rows
        from table in AboutRowsOf(merge.Fact.Fact)
        join fact in facts.Rows on new { merge.Fact.In, Fact = table } equals new { fact.In, fact.Fact }
        from slot in merge.In.Slots.Part(0, !IsSet(merge.Fact.Fact) ? 3 : IsCard(merge) ? 5 : 4).Rows
        select new Argument(
            merge.In, CoverAt(merge), slot.Number == 0 ? Parameter.CoverFact : slot.Number == 1 ? Parameter.CoverKeyRows : Parameter.CoverColumns, 0, 0, slot.Number < 2 ? 0 : slot.Number - 1,
            slot.Number == 0 ? Hand.Grown(merge.Fact.Number)
            : slot.Number == 1 ? Hand.Count(new Label(Parameter.TableRows, table.Number, 0))
            : Hand.Column(Made(merge.Fact, FindsBy(IsSet(merge.Fact.Fact), slot.Number - 1), 0)),
            null);

    // Candidates of a fact are put one after another.

    internal static int ConcatAt(Ref<GrownFact> fact, int which) => which switch { 0 => NoCandidates(fact), 1 => Candidates(fact), 2 => CandidatesOfRound(fact), _ => Times.AfterNodes(5, fact.Number, 0) };

    static bool IsAtOnce(Ref<DividedRepeat> repeat) => repeat.IsWithoutLoop;

    internal static Time ConcatTime(int step, Ref<GrownFact> fact, int which) => TimeOf(step, which == 2, ConcatAt(fact, which));

    static bool IsOnePerRow(Ref<Declared> fact) => AboutRowsOf(fact) is not null && !IsSet(fact);

    /// <summary>Whether the facts are put in the order of the rows that they are about at the end, so that they need not be sorted.</summary>
    static bool EndsInOrder(Ref<GrownFact> fact) => IsOnePerRow(fact.Fact) && !fact.IsHelper && fact.In.DeepestIn is null;

    /// <summary>How many times: at first there are none, then come those from before the loop, those of each round, and in the end all that are known.</summary>
    static int Concats(Ref<GrownFact> fact) => EndsInOrder(fact) || fact.IsHelper || fact.Fact.Nesting > 0 ? 3 : 4;

    [Rule]
    static Facts<Command> Concatenations(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        from slot in repeat.In.Slots.Part(0, Concats(fact)).Rows
        where (slot.Number & 1) == 1 || !IsAtOnce(repeat)
        select new Command(repeat.In, ConcatTime(repeat.Step, fact, slot.Number), CommandKind.Concat, null);

    [Rule]
    static Facts<Argument> Totals(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        from slot in repeat.In.Slots.Part(0, Concats(fact)).Rows
        where (slot.Number & 1) == 1 || !IsAtOnce(repeat)
        select new Argument(repeat.In, ConcatTime(repeat.Step, fact, slot.Number), Parameter.ConcatTotal, 0, 0, 0, Hand.NewCount(), null);

    [Rule]
    static Facts<Argument> Concatenated(Table<DividedRepeat> repeats, Table<TableColumn> columns) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        join column in columns.Rows on fact.Fact equals column.Table
        from slot in repeat.In.Slots.Part(0, Concats(fact)).Rows
        where (slot.Number & 1) == 1 || !IsAtOnce(repeat)
        select new Argument(repeat.In, ConcatTime(repeat.Step, fact, slot.Number), Parameter.ConcatTo, 0, 0, Labels.PartOf(column.Column, column.Leaf), Hand.NewColumn(column.As), null);

    /// <summary>What rules outside of the repeat gave comes last.</summary>
    const int Earlier = int.MaxValue;

    [Rule]
    static Facts<Argument> FromBefore(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        where !fact.IsHelper
        from slot in repeat.In.Slots.Part(0, 2).Rows
        select new Argument(
            repeat.In, ConcatTime(repeat.Step, fact, 1), slot.Number == 0 ? Parameter.ConcatRows : Parameter.ConcatFrom, slot.Number == 0 ? 0 : Earlier, 0, slot.Number == 0 ? Earlier : 0,
            Hand.Said(Giving.Earlier), fact.Fact);

    // A growing table has room for more rows than there are.
    [Rule]
    static Facts<Argument> FromKnown(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        where Concats(fact) == 4
        from slot in repeat.In.Slots.Part(0, 2).Rows
        select new Argument(
            repeat.In, ConcatTime(repeat.Step, fact, 3), slot.Number == 0 ? Parameter.ConcatRows : Parameter.ConcatFrom, slot.Number, 0, 1 - slot.Number,
            slot.Number == 0 ? Hand.Count(Made(fact, Parameter.MergeKnownRows, 0)) : Hand.List(), null);

    [Rule]
    static Facts<Argument> ColumnsFromKnown(Table<DividedRepeat> repeats, Table<TableColumn> columns) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        where Concats(fact) == 4
        join column in columns.Rows on fact.Fact equals column.Table
        let part = Labels.PartOf(column.Column, column.Leaf)
        select new Argument(repeat.In, ConcatTime(repeat.Step, fact, 3), Parameter.ConcatFrom, 1, 0, part, Hand.Column(Made(fact, Parameter.MergeKnown, part)), null);

    // The loop, how it ends, and what it hands to the next round.

    static Time InLoop(Ref<RoundRepeat> repeat, int place) => new(repeat.Step, Loop(repeat.Step), place);

    static int EndOfRound() => Times.AfterNodes(9, 0, 0);

    [Rule]
    static Facts<Command> OfRounds(Table<RoundRepeat> repeats) =>
        from repeat in repeats.Rows
        from slot in repeat.In.Slots.Part(0, 3).Rows
        select new Command(
            repeat.In, InLoop(repeat, slot.Number switch { 0 => 0, 1 => Times.BeforeNodes(6, 0, 1), _ => EndOfRound() }),
            slot.Number switch { 0 => CommandKind.Loop, 1 => CommandKind.Break, _ => CommandKind.Carry }, null);

    [Rule]
    static Facts<Argument> OfLoop(Table<RoundRepeat> repeats) =>
        from repeat in repeats.Rows
        from slot in repeat.In.Slots.Part(0, 2).Rows
        select new Argument(repeat.In, InLoop(repeat, 0), Parameter.LoopLimit + slot.Number, 0, 0, 0, slot.Number == 0 ? Hand.Number(0) : Hand.Rounds(Rounds.Waits), null);

    // Without anything new it ends.
    [Rule]
    static Facts<Argument> Ends(Table<RoundRepeat> repeats) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        select new Argument(repeat.In, InLoop(repeat, Times.BeforeNodes(6, 0, 1)), Parameter.BreakCounts, 0, 0, fact.Number + 1, Hand.Count(Made(fact, Parameter.MergeNewRows, 0)), null);

    [Rule]
    static Facts<Argument> Handed(Table<RoundRepeat> repeats) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        from slot in repeat.In.Slots.Part(0, 2).Rows
        select new Argument(
            repeat.In, InLoop(repeat, EndOfRound()), slot.Number == 0 ? Parameter.CarryCountsFrom : Parameter.CarryCountsTo, 0, 0, fact.Number + 1,
            Hand.Count(new Label(Parameter.ConcatTotal, slot.Number == 0 ? CandidatesOfRound(fact) : Candidates(fact), 0)), null);

    [Rule]
    static Facts<Argument> ColumnsHanded(Table<RoundRepeat> repeats, Table<TableColumn> columns) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        join column in columns.Rows on fact.Fact equals column.Table
        from slot in repeat.In.Slots.Part(0, 2).Rows
        let part = Labels.PartOf(column.Column, column.Leaf)
        select new Argument(
            repeat.In, InLoop(repeat, EndOfRound()), slot.Number == 0 ? Parameter.CarryFrom : Parameter.CarryTo, 0, 0,
            Labels.PartOf((repeat.Grows.IndexOf(fact) ?? 0) * 256 + column.Column, column.Leaf),
            Hand.Column(new Label(Parameter.ConcatTo, slot.Number == 0 ? CandidatesOfRound(fact) : Candidates(fact), part)), null);

    // What it leaves.

    static CommandKind MakesInOrder(Target target) => target switch { Target.Cpu => CommandKind.Produce, Target.Cuda => CommandKind.Compact, _ => CommandKind.Emplace };

    static int InOrderAt(Ref<GrownFact> fact) => Times.AfterNodes(5, fact.Number, 2);

    [Rule]
    static Facts<Running> InOrder(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        where EndsInOrder(fact)
        from table in AboutRowsOf(fact.Fact)
        from output in fact.FirstOutput
        from slot in repeat.In.Slots.Part(0, repeat.In.Target == Target.WebGpu ? 2 : 1).Rows
        let kind = slot.Number == 1 ? CommandKind.Apply : MakesInOrder(repeat.In.Target)
        select new Running(
            repeat.In, new Time(repeat.Step, InOrderAt(fact) - slot.Number, 0), 0, kind, slot.Number == 1 ? KernelForm.Counting : Routing.FormOf(kind), Routing.BodyAt(InOrderAt(fact)),
            new Label(Parameter.TableRows, table.Number, 0), null, null, output, Purpose.InOrder, output, 0);

    [Rule]
    static Facts<MadeTable> Left(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        where !fact.IsHelper && fact.In.DeepestIn is null
        let isInOrder = EndsInOrder(fact)
        let kind = MakesInOrder(repeat.In.Target)
        select new MadeTable(
            repeat.In, repeat.Step, fact, isInOrder ? Routing.MadeBy(kind, InOrderAt(fact)) : new Label(Parameter.ConcatTotal, ConcatAt(fact, 3), 0),
            isInOrder ? new Label(Routing.WritesOf(kind), InOrderAt(fact), 0) : new Label(Parameter.ConcatTo, ConcatAt(fact, 3), 0), isInOrder);

    // Rules that need no facts run before the loop. In it, each runs from everything that it reads.

    /// <summary>The rows that are new: those of a table, or those that facts which are new are about. All rows if a rule goes over them.</summary>
    static Label RowsBegun(Ref<Driving> drive) =>
        Beginning.IsAll(drive.Read) || drive.Read.GrownOf is not { } fact ? Labels.RowsOf(drive.Read)
        : Made(fact, drive.Read.Kind == NodeKind.Scan || drive.Read.IsOnlyGoneThrough ? Parameter.MergeNewRows : Parameter.MergeChangedRows, 0);

    [Rule]
    static Facts<Driving> Starts(Table<DividedRepeat> repeats, Table<BeginsAt> reads) =>
        from repeat in repeats.Rows
        join read in reads on repeat.Rules equals read.Read.Owner.In
        where Beginning.IsAll(read.Read) && !read.Read.Owner.NeedsFacts && !(IsAtOnce(repeat) && read.Read.Owner.Root.StillGrows)
        select new Driving(repeat.In, repeat.Step, 0, read.Read, read.Leaf, 0);

    [Rule]
    static Facts<Driving> Drives(Table<RoundRepeat> repeats, Table<BeginsAt> reads) =>
        from repeat in repeats.Rows
        join read in reads on repeat.Rules equals read.Read.Owner.In
        where !Beginning.IsAll(read.Read) || read.Read.Owner.BeginsAnew
        select new Driving(repeat.In, repeat.Step, Loop(repeat.Step), read.Read, read.Leaf, (int)read.Read.DriveOf);

    // Rules that only look whether there is a fact begin with all their rows.
    [Rule]
    static Facts<Driving> DrivesAtOnce(Table<FlowRepeat> repeats, Table<BeginsAt> reads) =>
        from repeat in repeats
        join read in reads on repeat.Rules equals read.Read.Owner.In
        where !Beginning.IsAll(read.Read) || (!read.Read.Owner.NeedsFacts && read.Read.Owner.Root.StillGrows)
        select new Driving(repeat.In, repeat.Step, Flowing.AtOncePlace, read.Read, read.Leaf, (int)read.Read.DriveOf);

    static Time TimeOf(Ref<Driving> drive, int place) => drive.Loop > 0 ? new(drive.Step, drive.Loop, place) : new(drive.Step, place, 0);

    static bool IsTurned(Ref<Node> step, Ref<Node> leaf) => step.Kind == NodeKind.Join && step.ComesFromSecond.Contains(leaf);

    static int TurnOf(Ref<Node> step, Ref<Node> leaf) => IsTurned(step, leaf) ? -1 : 0;

    /// <summary>Whether the rows that a step goes over are found one after another, because they still come.</summary>
    internal static bool Walks(Ref<Node> step, Ref<Driving> drive) =>
        step == drive.Leaf ? step.StillGrows
        : step.Kind == NodeKind.Members ? step.Second is { } set && set.IsGrowingSet
        : step.Kind == NodeKind.Join && (IsTurned(step, drive.Leaf) ? step.First : step.Second) is { } other && other.StillGrows;

    // On a processor one kernel does all of it. On a graphics card one ends at each step that goes over others, and that may be the rows that are
    // looked for first of all. Only where rows are found one after another and nothing else is gone over after that, one thread does that.

    /// <summary>Whether a rule has kernels of its own on a graphics card.</summary>
    static bool IsOnCard(Ref<Driving> drive) => drive.In.Target != Target.Cpu && drive.Loop >= 0;

    [Rule]
    static Facts<WalksLast> LastWalks(Table<Driving> drives, Table<OverBefore> overs, Table<Node> nodes) =>
        from drive in drives.Rows
        where IsOnCard(drive)
        join over in overs on drive.Read equals over.Read
        where over.Step.Kind == NodeKind.Rule
        join step in nodes.Rows on over.Number equals step.Number
        where Walks(step, drive)
        select new WalksLast(drive, step);

    [Rule]
    static Facts<Stretch> WithAll(Table<Driving> drives) => from drive in drives.Rows where drive.In.Target == Target.Cpu select new Stretch(drive, drive.Read.Owner.Root, -1);

    [Rule]
    static Facts<Stretch> ToSteps(Table<Driving> drives, Table<OverBefore> overs) =>
        from drive in drives.Rows
        where IsOnCard(drive)
        join over in overs on drive.Read equals over.Read
        where over.Step.Kind == NodeKind.Rule ? drive.WalksLast is null : Beginning.GoesOver(over.Step, over.Read) && drive.WalksLast != over.Step
        select new Stretch(drive, over.Step, over.Number);

    [Rule]
    static Facts<Stretch> ToFirst(Table<Driving> drives) =>
        from drive in drives.Rows
        where IsOnCard(drive) && Beginning.FindsRows(drive.Read, drive.Leaf) && drive.WalksLast != drive.Leaf
        select new Stretch(drive, drive.Leaf, -1);

    // The kernel that walks goes on from what was gone over before.
    [Rule]
    static Facts<Stretch> WithWalk(Table<Driving> drives, Table<OverBefore> overs) =>
        from drive in drives.Rows
        from last in drive.WalksLast
        join over in overs on new { drive.Read, Step = last } equals new { over.Read, over.Step }
        select new Stretch(drive, drive.Read.Owner.Root, over.Number);

    [Rule]
    static Facts<Stretch> WithFirstWalk(Table<Driving> drives) =>
        from drive in drives.Rows where drive.WalksLast is { } last && last == drive.Leaf select new Stretch(drive, drive.Read.Owner.Root, -1);

    /// <summary>Whether a fact that is there already need not be made again.</summary>
    internal static bool MakesOnce(Ref<Declared> fact) => IsOnePerRow(fact) && !HasValue(fact);

    /// <summary>
    /// Whether rules look a fact up before they make it, on a graphics card, which finds it by its words. Most of what the later rounds of a repeat find is known already:
    /// of the points-to rules of 20,000 variables 98.9 % of 2.8 billion. To store all that a round finds would take the memory for it, only to drop it in the next one.
    /// </summary>
    static bool LooksFirst(Ref<Declared> fact, Target target) => target != Target.Cpu && (IsSet(fact) || (!HasValue(fact) && !IsOnePerRow(fact)));

    static bool LeavesOutKnown(Ref<Stretch> stretch, Ref<Declared> fact) => stretch.Of.Loop > 0 && (MakesOnce(fact) || LooksFirst(fact, stretch.Of.In.Target));

    // Whether a rule may leave out rows after the last step that goes over others.
    [Rule]
    static Facts<TestsAtEnd> Tests(Table<Driving> drives, Table<OverBefore> overs, Table<ComesFrom> steps) =>
        from drive in drives.Rows
        join over in overs on drive.Read equals over.Read
        where over.Step.Kind == NodeKind.Rule
        join step in steps on drive.Leaf equals step.Leaf
        where (Shaping.Tests(step.Step.Kind) && step.Step.Number > over.Number) || (step.Step.Number == over.Number && (IsTurned(step.Step, drive.Leaf) ? step.Step.MeetsSomeOfFirst : step.Step.MeetsSome))
        select new TestsAtEnd(drive);

    [Rule]
    static Facts<GoesOverSome> Over(Table<Driving> drives, Table<OverBefore> overs) =>
        from drive in drives.Rows join over in overs on drive.Read equals over.Read where over.Step.Kind == NodeKind.Rule && over.Number >= 0 select new GoesOverSome(drive);

    static bool IsEnd(Ref<Stretch> stretch) => stretch.End.Kind == NodeKind.Rule;

    /// <summary>What a kernel does with the rows that it makes.</summary>
    static CommandKind KindOf(Ref<Stretch> stretch, Ref<Declared> fact) =>
        !IsEnd(stretch) ? (Walks(stretch.End, stretch.Of) ? CommandKind.Emplace : CommandKind.Apply)
        : stretch.Of.WalksLast is not null ? CommandKind.Emplace
        : !stretch.Of.TestsAtEnd && !LeavesOutKnown(stretch, fact) && !(stretch.Of.In.Target == Target.Cpu && stretch.Of.GoesOverSome) ? CommandKind.Apply
        : stretch.Of.In.Target == Target.Cpu ? CommandKind.Produce
        : stretch.Of.In.Target == Target.Cuda ? CommandKind.Compact : CommandKind.Emplace;

    static KernelForm FormOf(Ref<Stretch> stretch, CommandKind kind) =>
        kind == CommandKind.Emplace ? (stretch.Of.In.Target == Target.Cuda ? KernelForm.CountingAndStoring : KernelForm.Storing) : IsEnd(stretch) ? Routing.FormOf(kind) : KernelForm.Stage;

    /// <summary>The place of its command. Where the rows of a step are found one after another, it takes the place of what puts them next to each other.</summary>
    static int PlaceOf(Ref<Stretch> stretch, Ref<Node> output) =>
        IsEnd(stretch) ? Routing.PlaceOf(output, Routing.StoredBy, stretch.Of.Drive)
        : Walks(stretch.End, stretch.Of) ? ExpandedAt(stretch.End.Number, stretch.Of.Drive)
        : Routing.PlaceOf(stretch.End, Routing.RangesOf, stretch.Of.Drive);

    static int ExpandedAt(int number, int drive) => Times.Of(number, Routing.NumberOf(Routing.ExpandedBy, drive));

    static Label RowsOf(Ref<Stretch> stretch) => stretch.Over < 0 ? RowsBegun(stretch.Of) : new(Parameter.ExpandExpanded, ExpandedAt(stretch.Over, stretch.Of.Drive), 0);

    // On WebGPU a second one counts the rows of each before they are put next to each other.
    [Rule]
    static Facts<Running> Kernels(Table<Stretch> stretches) =>
        from stretch in stretches.Rows
        from output in stretch.Of.Read.Owner.Root.Second
        from fact in output.Declared
        let kind = KindOf(stretch, fact)
        let place = PlaceOf(stretch, output)
        from slot in stretch.Of.In.Slots.Part(0, kind == CommandKind.Emplace && stretch.Of.In.Target == Target.WebGpu ? 2 : 1).Rows
        select new Running(
            stretch.Of.In, TimeOf(stretch.Of, place - slot.Number), Routing.OwnDrive, slot.Number > 0 ? CommandKind.Apply : kind, slot.Number > 0 ? KernelForm.Counting : FormOf(stretch, kind), Routing.BodyAt(place),
            RowsOf(stretch), null, stretch.Of.Read.Owner.Root.First, stretch.Of.Read, IsEnd(stretch) ? Purpose.Fact : kind == CommandKind.Emplace ? Purpose.Members : Purpose.Ranges,
            IsEnd(stretch) ? output : stretch.End == stretch.Of.Leaf ? stretch.Of.Read : stretch.End, TurnOf(stretch.End, stretch.Of.Leaf));

    // Rows that are found one after another are named like those that are next to each other.
    [Rule]
    static Facts<AlsoCalled> WalkedRows(Table<Stretch> stretches) =>
        from stretch in stretches.Rows
        where !IsEnd(stretch) && Walks(stretch.End, stretch.Of)
        let place = ExpandedAt(stretch.End.Number, stretch.Of.Drive)
        from slot in stretch.Of.In.Slots.Part(0, 3).Rows
        select new AlsoCalled(
            stretch.Of.In, new Label(slot.Number switch { 0 => Parameter.ExpandExpanded, 1 => Parameter.ExpandOwner, _ => Parameter.ExpandRow }, place, 0),
            new Label(slot.Number == 0 ? Parameter.EmplaceMade : Parameter.EmplaceWrites, place, slot.Number));

    static Task TaskFor(Ref<Stretch> stretch, Ref<Node> step, bool goesOver) =>
        step.Number > stretch.Over ? (goesOver ? Task.GoOver : Task.Run)
        : !goesOver ? Task.Define
        : step.Number == stretch.Over && !Walks(step, stretch.Of) ? Task.Enter : Task.At;

    [Rule]
    static Facts<Doing> BeginsWithNew(Table<Stretch> stretches) =>
        from stretch in stretches.Rows
        from output in stretch.Of.Read.Owner.Root.Second
        let leaf = stretch.Of.Leaf
        where stretch.End != leaf
        let findsRows = Beginning.FindsRows(stretch.Of.Read, leaf)
        select new Doing(
            stretch.Of.In, Routing.BodyAt(PlaceOf(stretch, output)), -1, findsRows ? TaskFor(stretch, leaf, true) : Beginning.IsAll(stretch.Of.Read) ? Task.Bind : Task.BindNew, stretch.Of.Read,
            findsRows ? ExpandedAt(leaf.Number, stretch.Of.Drive) : 0);

    [Rule]
    static Facts<Doing> GoesOn(Table<Stretch> stretches, Table<ComesFrom> steps) =>
        from stretch in stretches.Rows
        from output in stretch.Of.Read.Owner.Root.Second
        join step in steps on stretch.Of.Leaf equals step.Leaf
        where step.Step.Number < stretch.End.Number
        let task = Beginning.GivesMember(step.Step, stretch.Of.Read) ? Task.DefineMember : TaskFor(stretch, step.Step, Shaping.GoesOver(step.Step.Kind))
        let place = task is Task.Enter or Task.At ? ExpandedAt(step.Step.Number, stretch.Of.Drive) : 0
        select new Doing(stretch.Of.In, Routing.BodyAt(PlaceOf(stretch, output)), step.Step.Number, task, step.Step, IsTurned(step.Step, stretch.Of.Leaf) ? -1 - place : place);

    [Rule]
    static Facts<Doing> OnlyNew(Table<Stretch> stretches) =>
        from stretch in stretches.Rows
        where IsEnd(stretch) && stretch.Of.Loop > 0
        from output in stretch.Of.Read.Owner.Root.Second
        from fact in output.Declared
        where LeavesOutKnown(stretch, fact)
        select new Doing(stretch.Of.In, Routing.BodyAt(PlaceOf(stretch, output)), Routing.AfterSteps - 1, MakesOnce(fact) ? Task.RequireNew : Task.RequireUnknown, output, 0);

    // Rows that refer to the row that a fact is about are found by lists of them, which are made once.

    static int ListsAt(Ref<Node> reference) => Times.AfterNodes(0, reference.Number, 0);

    [Rule]
    static Facts<Running> References(Table<DividedRepeat> repeats, Table<ReferenceList> lists) =>
        from repeat in repeats.Rows
        join one in lists on repeat.Rules equals one.Reference.Owner.In
        where !one.Leaf.StillGrows
        let place = ListsAt(one.Reference)
        select new Running(
            repeat.In, new Time(repeat.Step, place, 0), 0, CommandKind.Apply, KernelForm.Each, Routing.BodyAt(place), Labels.RowsOf(one.Leaf), null, null, one.Leaf, Purpose.Reference, one.Reference, 0);

    // Rows that still come are found by lists that get longer with them. In a loop only the new ones are looked at for that. If only what is
    // asked about them still grows, all are there already.

    static bool IsChained(Ref<Seek> side) => side.IsLookedFor && side.Relation.StillGrows;

    static Time ChainedAt(int step, Ref<Node> from, int place) => from.StillGrows ? new(step, Loop(step), place) : new(step, place, 0);

    /// <summary>In place of the number of a drive, for kernels that begin no rule.</summary>
    const int NoDrive = Routing.OwnDrive;

    [Rule]
    static Facts<Running> Chains(Table<DividedRepeat> repeats, Table<Seek> sides) =>
        from repeat in repeats.Rows
        join side in sides.Rows on repeat.Rules equals side.User.Owner.In
        where IsChained(side)
        from first in side.Relation.RouteFrom
        let place = Times.Of(side.User.Number, 2 * side.Number)
        select new Running(
            repeat.In, ChainedAt(repeat.Step, first, place), NoDrive, CommandKind.Chain, KernelForm.Chain, Routing.BodyAt(place), Labels.RowsOf(first), null, Shaping.RouteOrNone(side.Relation), first,
            Purpose.KeysInRounds, side.User, side.Number);

    [Rule]
    static Facts<Running> ChainedReferences(Table<DividedRepeat> repeats, Table<ReferenceList> lists) =>
        from repeat in repeats.Rows
        join one in lists on repeat.Rules equals one.Reference.Owner.In
        where one.Leaf.StillGrows
        let place = Times.BeforeNodes(8, one.Reference.Number, 0)
        select new Running(
            repeat.In, new Time(repeat.Step, Loop(repeat.Step), place), NoDrive, CommandKind.Chain, KernelForm.Chain, Routing.BodyAt(place), Labels.RowsOf(one.Leaf), null, null, one.Leaf, Purpose.Reference, one.Reference, 0);

    // In how many rounds each rule ran.

    static Time CountsRounds(int step, Ref<Owner> rule) => new(step, Loop(step), Times.Of(rule.Nodes.At(0) is { } first ? first.Number : 0, 0));

    static bool IsHelper(Ref<Owner> rule) => rule.Root.Second is { } output && output.GrownOf is { } fact && fact.IsHelper;

    [Rule]
    static Facts<Command> RoundsCounted(Table<RoundRepeat> repeats, Table<Owner> rules) =>
        from repeat in repeats.Rows
        join rule in rules.Rows on repeat.Rules equals rule.In
        where rule.Kind == OwnerKind.Rule && rule.Root.StillGrows && !IsHelper(rule)
        select new Command(repeat.In, CountsRounds(repeat.Step, rule), CommandKind.Tally, rule);

    [Rule]
    static Facts<Argument> RoundsTallied(Table<RoundRepeat> repeats, Table<Owner> rules) =>
        from repeat in repeats.Rows
        join rule in rules.Rows on repeat.Rules equals rule.In
        where rule.Kind == OwnerKind.Rule && rule.Root.StillGrows && !IsHelper(rule)
        from slot in repeat.In.Slots.Part(0, 2).Rows
        select new Argument(
            repeat.In, CountsRounds(repeat.Step, rule), Parameter.TallyTotal + slot.Number, 0, 0, 0, Hand.Count(slot.Number == 0 ? new Label(Parameter.RuleRounds, rule.Root.Number, 0) : Labels.One()), null);
}

/// <summary>What a repeat does with what its rules have made.</summary>
[Stage(Reads = [
    typeof(Partition), typeof(GrownFact), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(TableColumn), typeof(Slot), typeof(GrownOf),
    typeof(MadeFacts), typeof(Running), typeof(RouteOf), typeof(Seek), typeof(WordsOfSide), typeof(RunsInRounds)])]
public static class Collecting
{
    /// <summary>Which of these takes what a rule gave.</summary>
    static int WhichOf(Ref<MadeFacts> made) => made.At.Inside > 0 ? 2 : 1;

    [Rule]
    static Facts<Argument> FromRules(Table<MadeFacts> all) =>
        from made in all.Rows
        where made.In.RunsInRounds.Contains(made.Output.Owner.In) && !made.IsClaimed
        from fact in made.Output.GrownOf
        from slot in made.In.Slots.Part(0, 2).Rows
        select new Argument(
            made.In, Repeating.ConcatTime(made.At.Step, fact, WhichOf(made)), slot.Number == 0 ? Parameter.ConcatRows : Parameter.ConcatFrom, slot.Number == 0 ? 0 : made.First.Of, 0, slot.Number == 0 ? made.First.Of : 0,
            slot.Number == 0 ? Hand.Count(made.Rows) : Hand.List(), null);

    [Rule]
    static Facts<Argument> ColumnsFromRules(Table<MadeFacts> all, Table<TableColumn> columns) =>
        from made in all.Rows
        where made.In.RunsInRounds.Contains(made.Output.Owner.In) && !made.IsClaimed
        from fact in made.Output.GrownOf
        join column in columns.Rows on fact.Fact equals column.Table
        let part = Labels.PartOf(column.Column, column.Leaf)
        select new Argument(
            made.In, Repeating.ConcatTime(made.At.Step, fact, WhichOf(made)), Parameter.ConcatFrom, made.First.Of, 0, part, Hand.Column(new Label(made.First.As, made.First.Of, part)), null);

    // How much each rule made.

    [Rule]
    static Facts<Command> RowsCounted(Table<MadeFacts> all) =>
        from made in all.Rows
        where made.In.RunsInRounds.Contains(made.Output.Owner.In)
        from fact in made.Output.GrownOf
        where !fact.IsHelper
        select new Command(made.In, Routing.After(made.At), CommandKind.Tally, made.Output.Owner);

    [Rule]
    static Facts<Argument> RowsTallied(Table<MadeFacts> all) =>
        from made in all.Rows
        where made.In.RunsInRounds.Contains(made.Output.Owner.In)
        from fact in made.Output.GrownOf
        where !fact.IsHelper
        from slot in made.In.Slots.Part(0, 2).Rows
        select new Argument(
            made.In, Routing.After(made.At), Parameter.TallyTotal + slot.Number, 0, 0, 0, Hand.Count(slot.Number == 0 ? new Label(Parameter.RuleRows, made.Output.Owner.Root.Number, 0) : made.Rows), null);

    // How rows are found by what they refer to.

    /// <summary>Whether a kernel makes one column of numbers.</summary>
    static bool MakesNumbers(Purpose purpose) => purpose is Purpose.Reference or Purpose.Depth or Purpose.FinalPlace or Purpose.IsAtDepth or Purpose.NextPlace or Purpose.IsLeft;

    [Rule]
    static Facts<Argument> NumbersWritten(Table<Running> runs) =>
        from run in runs.Rows where MakesNumbers(run.Makes) && !IsChain(run) select new Argument(run.In, run.At, Parameter.ApplyWrites, 0, 0, 1, Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Command> Listed(Table<Running> runs) =>
        from run in runs.Rows where run.Makes == Purpose.Reference && !IsChain(run) select new Command(run.In, new Time(run.At.Step, run.At.At + 1, 0), CommandKind.Gather, run.For.Owner);

    static Handed ArgumentOfList(Ref<Running> run, Ref<Declared> table, int number) => number switch
    {
        0 => Hand.Column(new Label(Parameter.ApplyWrites, run.At.At, 1)),
        1 => Hand.Column(Labels.RowNumber()),
        2 => Hand.Count(run.Rows),
        3 => Hand.Count(new Label(Parameter.TableRows, table.Number, 0)),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    [Rule]
    static Facts<Argument> OfLists(Table<Running> runs) =>
        from run in runs.Rows
        where run.Makes == Purpose.Reference && !IsChain(run)
        from type in run.For.Type
        from table in type.Declared
        from slot in run.In.Slots.Part(0, 6).Rows
        select new Argument(run.In, new Time(run.At.Step, run.At.At + 1, 0), Parameter.GatherKey + slot.Number, 0, 0, 0, ArgumentOfList(run, table, slot.Number), null);

    // And those that still come.

    static bool IsChain(Ref<Running> run) => run.Do == CommandKind.Chain;

    [Rule] static Facts<Doing> BindsChained(Table<Running> runs) => from run in runs.Rows where IsChain(run) select new Doing(run.In, run.Body, -1, Task.Bind, run.From, 0);

    [Rule]
    static Facts<Doing> DefinesChained(Table<Running> runs) =>
        from run in runs.Rows where IsChain(run) from route in run.Route from step in route.RouteOf select new Doing(run.In, run.Body, step.Number, Task.Define, step, 0);

    [Rule]
    static Facts<Argument> ReferenceChained(Table<Running> runs) =>
        from run in runs.Rows where IsChain(run) && run.Makes == Purpose.Reference select new Argument(run.In, run.At, Parameter.ChainWords, 0, 0, 1, Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Argument> KeysChained(Table<Running> runs, Table<Seek> sides) =>
        from run in runs.Rows
        where run.Makes == Purpose.KeysInRounds
        join side in sides.Rows on new { User = run.For, run.Number } equals new { side.User, side.Number }
        from slot in run.In.Slots.Part(1, (int)side.WordsOfSide).Rows
        select new Argument(run.In, run.At, Parameter.ChainWords, 0, 0, slot.Number, Hand.NewColumn(Stored.Narrow), null);
}
