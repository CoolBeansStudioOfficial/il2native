using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Parallel;

namespace Canopy.Compiler.Rules;

// What rules make of a fact is combined into its table once all of them have run. How depends on what is known of the fact: whether every row
// that it could be about has a place, whether there is at most one for each row, or whether its rows must be put in an order first.

/// <summary>How the table of a fact is made.</summary>
public enum FinishingWay
{
    /// <summary>What was made is the table: its rows are different and in order already.</summary>
    AsItIs,

    /// <summary>Every row that it could be about has a place. The table has those of them that were given something.</summary>
    ByPlace,

    /// <summary>The same without a table, because rules only ask for the fact of a row that they have.</summary>
    InPlace,

    /// <summary>There is at most one for each row, and the best goes to the place of its row.</summary>
    ByRow,

    /// <summary>There is one for each row, so each value only goes to the place of its row.</summary>
    Scattered,

    /// <summary>There is at most one for each, so the values go to their places, and the rows that got none are left out.</summary>
    ScatteredSome,

    /// <summary>Rows are put in an order, and those that are about the same are combined.</summary>
    Sorted,

    /// <summary>The same for a set, whose members are all kept.</summary>
    SortedSet,

    /// <summary>The same for one that is unknown if it has more members than a limit.</summary>
    LimitedSet,
}

/// <summary>What a plan does with one of its facts.</summary>
/// <param name="IsDirect">Whether each row that it could be about has a place for it, and there is no table.</param>
/// <param name="HasPlaces">Whether what is made of it goes straight to such places, even if they become a table then.</param>
/// <param name="IsOfOneRule">Whether only one rule makes it.</param>
/// <param name="First">The first step that makes it, and the one after which it is finished. Both are as in <see cref="Time.Step"/>.</param>
/// <param name="GrownAt">The step of the repeat that makes it, or -1. That goes on with what was made before it.</param>
/// <param name="IsGrownInOrder">Whether what that leaves is different and in order.</param>
/// <param name="Way">How its table is made, if what rules made is not the table already.</param>
/// <param name="IsRead">Whether a rule asks for the fact of a row.</param>
/// <param name="HasTable">Whether it is finished like this. A solution may store it at once where it is asked for.</param>
[Table] public readonly partial record struct FactIn(
    Ref<Partition> In, Ref<Declared> Fact, bool IsDirect, bool HasPlaces, bool IsOfOneRule, int First, int Last, int GrownAt, bool IsGrownInOrder, FinishingWay Way, bool IsRead, bool HasTable, bool IsSortedByOne, bool IsOfPairs);

/// <summary>
/// A column of the places that a fact has for each row that it could be about: whether the row has any, and the columns of the values. A fact of
/// which there must be only one value has that in the columns that it is stored in, and a reference there says itself whether it is there.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct PlacePart(Ref<Partition> In, Ref<Declared> Fact, Parameter As, int Part);

/// <summary>Rows that a rule, a solution or a repeat has made of a fact, which have not gone to its places.</summary>
/// <param name="Number">Which of the results of the step it is.</param>
/// <param name="IsFinal">Whether its rows are different and in order, and nothing else makes any.</param>
[Fact(Combine.Any)] public readonly partial record struct MadePart(Ref<FactIn> Of, int Step, int Number, bool IsFinal);

[Fact(Combine.Sum)] public readonly partial record struct PartsOfFact(Ref<FactIn> Fact, long Number);

[Fact(Combine.Any)] public readonly partial record struct HasFinalPart(Ref<FactIn> Fact);

/// <summary>A fact whose table is made.</summary>
/// <param name="First">The step from which on it needs its places, if it has any.</param>
/// <param name="Last">The step after which it is finished.</param>
/// <param name="Parts">How many parts there are.</param>
/// <param name="IsRead">Whether a rule asks for the fact of a row.</param>
[Fact(Combine.Any)] public readonly partial record struct Finishing(Ref<Partition> In, int First, int Last, Ref<Declared> Fact, FinishingWay Way, int Parts, bool IsRead, bool IsSortedByOne);

/// <summary>A command with a kernel that goes over rows of a table that is made.</summary>
[Fact(Combine.Any)] public readonly partial record struct TableRunning(Ref<Finishing> Of, int Step, int Number, CommandKind Do, KernelForm Form, Label Rows, Task Gives, int Part);

/// <summary>A column that such a kernel makes.</summary>
[Fact(Combine.Any)] public readonly partial record struct TableWrites(Ref<Finishing> Of, int Number, int Place, Stored As);

/// <summary>A command for it without a kernel, and what it is given.</summary>
[Fact(Combine.Any)] public readonly partial record struct TableCommand(Ref<Finishing> Of, int Step, int Number, CommandKind Do);

[Fact(Combine.Any)] public readonly partial record struct TableArgument(Ref<Finishing> Of, int Step, int Number, Parameter As, int Item, int Place, Handed Value, bool IsAboutTable);

/// <summary>How many words order all columns of a fact, and how many its key.</summary>
[Fact(Combine.Sum)] public readonly partial record struct WordsOfFact(Ref<Declared> Fact, long Number);

[Fact(Combine.Sum)] public readonly partial record struct WordsOfKey(Ref<Declared> Fact, long Number);

/// <summary>A part of a column of a table, with its place among all of them.</summary>
[Fact(Combine.Any)] public readonly partial record struct FactColumn(Ref<Finishing> Of, int Part, Stored As, bool IsKey);

/// <summary>How many columns a table has before one.</summary>
[Fact(Combine.Sum)] public readonly partial record struct ColumnsBeforeIn(Ref<FactColumn> Of, long Number);

/// <summary>A fact that is put together with what a closure found, once it is finished.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsJoinedToClosure(Ref<Finishing> Of);

[Stage(Reads = [typeof(Closure), typeof(FindsClosure), typeof(Partition), typeof(DividedRule), typeof(FactIn), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(ResultAlong), typeof(FoldedResult), typeof(Folding), typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(TypeColumn), typeof(TableColumn), typeof(Slot), typeof(IsInOrder), typeof(IsComposedInOrder)])]
public static class Completing
{
    // The numbers of the commands for one table, in their order. The columns that a row number or a place is found by come last, when all tables
    // of a step are there.

    internal const int Started = 0, StartedValue = 1, UpdatedFrom = 100, Joined = 40, Deepened = 41, CountedDeep = 42, RequiredDeep = 43, Worded = 44, SortedAll = 45, DividedKeys = 46, DividedAll = 47, Required = 48,
        Picked = 49, Totalled = 50, TakenKeys = 51, DividedSets = 52, Sized = 53, ExpandedSets = 54, MembersOf = 55, TakenAll = 56, KeptUnknown = 57, StartsOfUnknown = 58, MembersOfUnknown = 59,
        KeysOfUnknown = 60, BeforeSets = 61, Lists = 62, SettledAll = 63, MergedAll = 64, OrderedSizes = 65, Ordered = 66, ScatteredFrom = 200, Kept = 900, ReadAll = 901, Indexed = 1000, IndexedCounts = 1001;

    /// <summary>The places that rules give something to are there before the first of them runs.</summary>
    internal static int PlaceOf(int table, int number) => number < Joined ? Times.BeforeNodes(table, number) : Times.OfTable(table, number);

    static int PlaceOf(Ref<Finishing> of, int number) => PlaceOf(of.Fact.Number, number);

    internal static Label At(Ref<Finishing> of, Parameter parameter, int number, int part) => new(parameter, PlaceOf(of, number), part);

    static bool IsSorted(FinishingWay way) => way is FinishingWay.Sorted or FinishingWay.SortedSet or FinishingWay.LimitedSet;

    static bool IsSet(FinishingWay way) => way is FinishingWay.SortedSet or FinishingWay.LimitedSet;

    static bool HasPlaces(FinishingWay way) => way is FinishingWay.ByPlace or FinishingWay.InPlace;

    static bool HasTable(Ref<Finishing> of) => of.Way != FinishingWay.InPlace;

    static bool IsJoined(Ref<Finishing> of) => of.Parts != 1 && (IsSorted(of.Way) || of.Way == FinishingWay.ByRow);

    /// <summary>The rows that all rules have made.</summary>
    static Label RowsOf(Ref<Finishing> of) => IsJoined(of) ? At(of, Parameter.ConcatTotal, Joined, 0) : new(Parameter.PartRows, PartOf(of, 0), 0);

    internal static Label ColumnOf(Ref<Finishing> of, int part) => IsJoined(of) ? At(of, Parameter.ConcatTo, Joined, part) : new(Parameter.PartColumn, PartOf(of, 0), part);

    /// <summary>The number of what one of the rules has made.</summary>
    internal static int PartOf(Ref<Finishing> of, int part) => PartOf(of.Fact, part);

    internal static int PartOf(Ref<Declared> fact, int part) => fact.Number * 1024 + part;

    /// <summary>The rows that the fact could be about.</summary>
    static Label KeyRows(Ref<Finishing> of) => of.Fact.Columns.At(0) is { } key && key.Type.Declared is { } table ? new(Parameter.TableRows, table.Number, 0) : Labels.One();

    static bool IsSum(Ref<Finishing> of) => of.Fact.Combine == Combining.Sum;

    static bool SaysItself(Ref<Declared> fact) => fact.Combine == Combining.Only && fact.Columns.At(fact.Keys) is { } value && value.Type.Form == TypeForm.Ref;

    // What was made.

    [Rule]
    static Facts<MadePart> OfRules(Table<DividedRule> rules, Table<FactIn> facts) =>
        from one in rules.Rows
        where !one.GoesToPlaces
        from output in one.Rule.Root.Second
        join fact in facts.Rows on new { one.In, Fact = output.Declared } equals new { fact.In, Fact = (Ref<Declared>?)fact.Fact }
        where output.Kind == NodeKind.Emit && one.Step > fact.GrownAt
        select new MadePart(fact, one.Step, 0, false);

    static bool IsStoredBy(Landing landing) => landing is Landing.Next or Landing.Every;

    [Rule]
    static Facts<MadePart> OfSolutions(Table<ResultAlong> results, Table<FactIn> facts) =>
        from one in results.Rows
        where IsStoredBy(one.Goes)
        from output in one.Result.Second
        join fact in facts.Rows on new { one.In, Fact = output.Declared } equals new { fact.In, Fact = (Ref<Declared>?)fact.Fact }
        where one.At.Step > fact.GrownAt
        select new MadePart(fact, one.At.Step, one.Number, one.IsFinal);

    [Rule]
    static Facts<MadePart> OfFolds(Table<FoldedResult> results, Table<FactIn> facts) =>
        from one in results.Rows
        where IsStoredBy(one.Goes)
        from output in one.Result.Second
        join fact in facts.Rows on new { one.Of.In, Fact = output.Declared } equals new { fact.In, Fact = (Ref<Declared>?)fact.Fact }
        where one.Of.Step > fact.GrownAt
        select new MadePart(fact, one.Of.Step, one.Number, one.IsFinal);

    static bool SaysWhetherThere(Ref<Declared> fact) => fact.Combine == Combining.Only && fact.Columns.At(fact.Keys) is { } value && value.Type.Form == TypeForm.Ref;

    [Rule]
    static Facts<PlacePart> PlacesThere(Table<FactIn> facts) =>
        from fact in facts.Rows where !SaysWhetherThere(fact.Fact) select new PlacePart(fact.In, fact.Fact, Parameter.PlaceIsThere, 0);

    [Rule]
    static Facts<PlacePart> PlacesOfOne(Table<FactIn> facts, Table<TableColumn> columns) =>
        from fact in facts.Rows
        where fact.Fact.Combine == Combining.Only
        join column in columns.Rows on fact.Fact equals column.Table
        where column.Column == fact.Fact.Keys
        select new PlacePart(fact.In, fact.Fact, Parameter.PlaceValue, column.Leaf + 1);

    [Rule]
    static Facts<PlacePart> PlacesOfValue(Table<FactIn> facts) =>
        from fact in facts.Rows
        where fact.Fact.Combine != Combining.Only
        from value in fact.Fact.Columns.At(fact.Fact.Keys)
        select new PlacePart(fact.In, fact.Fact, Parameter.PlaceValue, 1);

    [Rule] static Facts<MadePart> OfRepeats(Table<FactIn> facts) => from fact in facts.Rows where fact.GrownAt >= 0 select new MadePart(fact, fact.GrownAt, 0, fact.IsGrownInOrder);

    [Rule] static Facts<PartsOfFact> CountParts(Table<MadePart> parts) => from part in parts select new PartsOfFact(part.Of, 1);

    [Rule] static Facts<HasFinalPart> Final(Table<MadePart> parts) => from part in parts where part.IsFinal select new HasFinalPart(part.Of);

    [Rule]
    static Facts<Finishing> Finishes(Table<FactIn> facts) =>
        from fact in facts.Rows
        where fact.HasTable
        select new Finishing(
            fact.In, fact.HasPlaces ? fact.First : fact.Last, fact.Last, fact.Fact, fact.PartsOfFact == 1 && (fact.HasFinalPart || fact.IsInOrder || fact.IsComposedInOrder) ? FinishingWay.AsItIs : fact.Way, (int)fact.PartsOfFact, fact.IsRead, fact.IsSortedByOne);

    [Rule]
    static Facts<FactColumn> Columns(Table<Finishing> all, Table<TableColumn> columns) =>
        from one in all.Rows
        join column in columns.Rows on one.Fact equals column.Table
        select new FactColumn(one, Labels.PartOf(column.Column, column.Leaf), column.As, column.Column < one.Fact.Keys);

    [Rule]
    static Facts<WordsOfFact> CountWords(Table<Declared> tables, Table<TypeColumn> columns) =>
        from table in tables.Rows where table.IsFact from field in table.Columns.Rows join column in columns.Rows on field.Type equals column.Type select new WordsOfFact(table, column.As == Stored.Wide ? 2 : 1);

    [Rule]
    static Facts<WordsOfKey> CountKeyWords(Table<Declared> tables, Table<TypeColumn> columns) =>
        from table in tables.Rows
        where table.IsFact
        from field in table.Columns.Part(0, table.Keys).Rows
        join column in columns.Rows on field.Type equals column.Type
        select new WordsOfKey(table, column.As == Stored.Wide ? 2 : 1);

    /// <summary>The words that rows are sorted by. How deep a row is nested follows from its key, so it can lead. It has the first place.</summary>
    static int WordsOf(Ref<Declared> fact) => fact.Combine == Combining.Sum ? (int)fact.WordsOfKey : (int)fact.WordsOfFact;

    static Label WordOf(Ref<Finishing> of, int place) => place == 0 ? At(of, Parameter.ApplyWrites, Deepened, 1) : At(of, Parameter.ApplyWrites, Worded, place);

    static int FirstWord(Ref<Declared> fact) => fact.Nesting > 0 ? 0 : 1;

    // Places, before the first rule gives anything to them.

    [Rule]
    static Facts<TableRunning> Starts(Table<Finishing> all) =>
        from one in all.Rows where HasPlaces(one.Way) && one.Fact.Combine != Combining.Only select new TableRunning(one, one.First, Started, CommandKind.Apply, KernelForm.Each, KeyRows(one), Task.GiveStart, 0);

    [Rule] static Facts<TableWrites> StartsWritten(Table<Finishing> all) => from one in all.Rows where HasPlaces(one.Way) && one.Fact.Combine != Combining.Only select new TableWrites(one, Started, 1, Stored.Narrow);

    [Rule]
    static Facts<TableWrites> StartValues(Table<Finishing> all) =>
        from one in all.Rows
        where HasPlaces(one.Way) && one.Fact.Combine != Combining.Only && one.Fact.Columns.Count > one.Fact.Keys
        select new TableWrites(one, Started, 2, IsSum(one) ? Stored.Wide : Stored.Narrow);

    static bool HasOnly(Ref<Finishing> of) => HasPlaces(of.Way) && of.Fact.Combine == Combining.Only;

    [Rule] static Facts<TableCommand> StartsOne(Table<Finishing> all) => from one in all.Rows where HasOnly(one) && !SaysItself(one.Fact) select new TableCommand(one, one.First, Started, CommandKind.Scatter);

    /// <summary>Fills a column with one value: no rows are put into it, and that is what the others get.</summary>
    static Handed ArgumentOfFill(Label places, Stored stored, int value, int number) => number switch
    {
        0 or 1 => Hand.Column(Labels.RowNumber()),
        2 => Hand.Count(Labels.Never()),
        3 => Hand.Count(places),
        4 => Hand.NewColumn(stored),
        _ => Hand.Number(value),
    };

    [Rule]
    static Facts<TableArgument> StartsOneBy(Table<Finishing> all) =>
        from one in all.Rows
        where HasOnly(one) && !SaysItself(one.Fact)
        from slot in one.In.Slots.Part(0, 6).Rows
        select new TableArgument(one, one.First, Started, Parameter.ScatterAt + slot.Number, 0, 0, ArgumentOfFill(KeyRows(one), Stored.Narrow, 0, slot.Number), false);

    [Rule]
    static Facts<TableCommand> StartsValue(Table<FactColumn> columns) =>
        from column in columns where HasOnly(column.Of) && !column.IsKey select new TableCommand(column.Of, column.Of.First, StartedValue + LeafOf(column.Part), CommandKind.Scatter);

    static int LeafOf(int part) => (part - 1) % 64;

    [Rule]
    static Facts<TableArgument> StartsValueBy(Table<FactColumn> columns) =>
        from column in columns
        where HasOnly(column.Of) && !column.IsKey
        from slot in column.Of.In.Slots.Part(0, 6).Rows
        select new TableArgument(
            column.Of, column.Of.First, StartedValue + LeafOf(column.Part), Parameter.ScatterAt + slot.Number, 0, 0, ArgumentOfFill(KeyRows(column.Of), column.As, SaysItself(column.Of.Fact) ? -1 : 0, slot.Number), false);

    [Rule]
    static Facts<AlsoCalled> PlacesIsThere(Table<Finishing> all) =>
        from one in all.Rows
        where HasPlaces(one.Way) && !SaysItself(one.Fact)
        select new AlsoCalled(one.In, new Label(Parameter.PlaceIsThere, one.Fact.Number, 0), HasOnly(one) ? At(one, Parameter.ScatterResult, Started, 0) : At(one, Parameter.ApplyWrites, Started, 1));

    [Rule]
    static Facts<AlsoCalled> PlacesValue(Table<FactColumn> columns) =>
        from column in columns
        where HasPlaces(column.Of.Way) && !column.IsKey && (HasOnly(column.Of) || LeafOf(column.Part) == 0)
        select new AlsoCalled(
            column.Of.In, new Label(Parameter.PlaceValue, column.Of.Fact.Number, LeafOf(column.Part) + 1),
            HasOnly(column.Of) ? At(column.Of, Parameter.ScatterResult, StartedValue + LeafOf(column.Part), 0) : At(column.Of, Parameter.ApplyWrites, Started, 2));

    // What did not go there at once does now.
    [Rule]
    static Facts<TableRunning> Updates(Table<Finishing> all) =>
        from one in all.Rows
        where HasPlaces(one.Way)
        from slot in one.In.Slots.Part(0, one.Parts).Rows
        select new TableRunning(one, one.Last, UpdatedFrom + slot.Number, CommandKind.Update, KernelForm.SharedChange, new Label(Parameter.PartRows, PartOf(one, slot.Number), 0), Task.GiveToPlace, slot.Number);

    [Rule]
    static Facts<TableArgument> UpdatesValue(Table<TableRunning> runs, Table<FactColumn> columns) =>
        from run in runs.Rows
        where run.Do == CommandKind.Update
        join column in columns on run.Of equals column.Of
        where !column.IsKey && (HasOnly(run.Of) || LeafOf(column.Part) == 0)
        select new TableArgument(
            run.Of, run.Step, run.Number, Parameter.UpdateChanges, 0, LeafOf(column.Part) + 1, Hand.Column(new Label(Parameter.PlaceValue, run.Of.Fact.Number, LeafOf(column.Part) + 1)), false);

    [Rule]
    static Facts<TableArgument> UpdatesIsThere(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Do == CommandKind.Update && !SaysItself(run.Of.Fact)
        select new TableArgument(run.Of, run.Step, run.Number, Parameter.UpdateChanges, 0, 1000, Hand.Column(new Label(Parameter.PlaceIsThere, run.Of.Fact.Number, 0)), false);

    [Rule] static Facts<TableCommand> Keeps(Table<Finishing> all) => from one in all.Rows where one.Way == FinishingWay.ByPlace select new TableCommand(one, one.Last, Kept, CommandKind.Keep);

    static Handed ArgumentOfKeep(Label flags, Label rows, int number) => number switch { 0 => Hand.Column(flags), 1 => Hand.Count(rows), 2 => Hand.NewCount(), _ => Hand.NewColumn(Stored.Narrow) };

    [Rule]
    static Facts<TableArgument> KeepsBy(Table<Finishing> all) =>
        from one in all.Rows
        where one.Way == FinishingWay.ByPlace
        from slot in one.In.Slots.Part(0, 4).Rows
        select new TableArgument(one, one.Last, Kept, Parameter.KeepFlags + slot.Number, 0, 0, ArgumentOfKeep(new Label(Parameter.PlaceIsThere, one.Fact.Number, 0), KeyRows(one), slot.Number), false);

    [Rule]
    static Facts<TableRunning> Reads(Table<Finishing> all) =>
        from one in all.Rows
        where one.Way == FinishingWay.ByPlace && one.Fact.Columns.Count > one.Fact.Keys
        select new TableRunning(one, one.Last, ReadAll, CommandKind.Apply, KernelForm.Each, At(one, Parameter.KeepKept, Kept, 0), Task.GiveTotals, 0);

    [Rule] static Facts<TableWrites> ReadsValues(Table<FactColumn> columns) => from column in columns where column.Of.Way == FinishingWay.ByPlace && !column.IsKey select new TableWrites(column.Of, ReadAll, column.Part, column.As);

    // All parts together.

    [Rule] static Facts<TableCommand> Joins(Table<Finishing> all) => from one in all.Rows where IsJoined(one) select new TableCommand(one, one.Last, Joined, CommandKind.Concat);

    [Rule] static Facts<TableArgument> JoinsInto(Table<Finishing> all) => from one in all.Rows where IsJoined(one) select new TableArgument(one, one.Last, Joined, Parameter.ConcatTotal, 0, 0, Hand.NewCount(), false);

    [Rule]
    static Facts<TableArgument> JoinsRows(Table<Finishing> all) =>
        from one in all.Rows
        where IsJoined(one)
        from slot in one.In.Slots.Part(0, one.Parts).Rows
        select new TableArgument(one, one.Last, Joined, Parameter.ConcatRows, 0, slot.Number + 1, Hand.Count(new Label(Parameter.PartRows, PartOf(one, slot.Number), 0)), false);

    [Rule]
    static Facts<TableArgument> JoinsLists(Table<Finishing> all) =>
        from one in all.Rows where IsJoined(one) from slot in one.In.Slots.Part(0, one.Parts).Rows select new TableArgument(one, one.Last, Joined, Parameter.ConcatFrom, slot.Number, 0, Hand.List(), false);

    [Rule]
    static Facts<TableArgument> JoinsColumns(Table<FactColumn> columns) =>
        from column in columns
        where IsJoined(column.Of)
        from slot in column.Of.In.Slots.Part(0, column.Of.Parts).Rows
        select new TableArgument(column.Of, column.Of.Last, Joined, Parameter.ConcatFrom, slot.Number, column.Part, Hand.Column(new Label(Parameter.PartColumn, PartOf(column.Of, slot.Number), column.Part)), false);

    [Rule]
    static Facts<TableArgument> JoinsTo(Table<FactColumn> columns) =>
        from column in columns where IsJoined(column.Of) select new TableArgument(column.Of, column.Of.Last, Joined, Parameter.ConcatTo, 0, column.Part, Hand.NewColumn(column.As), false);

    // Words.

    static bool HasWords(Ref<Finishing> of) => IsSorted(of.Way) || (of.Way == FinishingWay.ByRow && (of.In.Target != Target.Cpu || of.Fact.Combine != Combining.Only));

    [Rule]
    static Facts<TableRunning> Words(Table<Finishing> all) =>
        from one in all.Rows where HasWords(one) && WordsOf(one.Fact) > 0 select new TableRunning(one, one.Last, Worded, CommandKind.Apply, KernelForm.Each, RowsOf(one), Task.GiveWords, 0);

    /// <summary>On the CPU the row itself says where a fact goes that there is one of for each, and only its value is compared.</summary>
    static int FirstNeeded(Ref<Finishing> of) => of.Way == FinishingWay.ByRow && of.In.Target == Target.Cpu ? (int)of.Fact.WordsOfKey : 0;

    [Rule]
    static Facts<TableWrites> WordsWritten(Table<Finishing> all) =>
        from one in all.Rows
        where HasWords(one)
        from slot in one.In.Slots.Part(1, WordsOf(one.Fact)).Rows
        where slot.Number > FirstNeeded(one)
        select new TableWrites(one, Worded, slot.Number, Stored.Narrow);

    [Rule]
    static Facts<TableRunning> Depths(Table<Finishing> all) =>
        from one in all.Rows where IsSorted(one.Way) && one.Fact.Nesting > 0 select new TableRunning(one, one.Last, Deepened, CommandKind.Apply, KernelForm.Each, RowsOf(one), Task.GiveDepth, 0);

    [Rule] static Facts<TableWrites> DepthsWritten(Table<Finishing> all) => from one in all.Rows where IsSorted(one.Way) && one.Fact.Nesting > 0 select new TableWrites(one, Deepened, 1, Stored.Narrow);

    [Rule]
    static Facts<TableRunning> CountsDeep(Table<Finishing> all) =>
        from one in all.Rows where IsSorted(one.Way) && one.Fact.Nesting > 0 select new TableRunning(one, one.Last, CountedDeep, CommandKind.Count, KernelForm.Count, RowsOf(one), Task.CountDeep, 0);

    [Rule]
    static Facts<TableArgument> CountsDeepInto(Table<Finishing> all) =>
        from one in all.Rows
        where IsSorted(one.Way) && one.Fact.Nesting > 0
        from slot in one.In.Slots.Part(0, 2).Rows
        select new TableArgument(one, one.Last, CountedDeep, Parameter.CountNumbers + slot.Number, 0, slot.Number, slot.Number == 0 ? Hand.NewColumn(Stored.Narrow) : Hand.NewCount(), false);

    [Rule] static Facts<TableCommand> RequiresDepth(Table<Finishing> all) => from one in all.Rows where IsSorted(one.Way) && one.Fact.Nesting > 0 select new TableCommand(one, one.Last, RequiredDeep, CommandKind.MustEqual);

    [Rule]
    static Facts<TableArgument> RequiresDepthBy(Table<Finishing> all) =>
        from one in all.Rows
        where IsSorted(one.Way) && one.Fact.Nesting > 0
        from slot in one.In.Slots.Part(0, 3).Rows
        select new TableArgument(
            one, one.Last, RequiredDeep, Parameter.MustEqualExpected + slot.Number, 0, 0,
            slot.Number == 0 ? Hand.Count(Labels.Never()) : slot.Number == 1 ? Hand.Count(At(one, Parameter.CountResults, CountedDeep, 1)) : Hand.Said(Giving.TooDeep), slot.Number == 2);

    // Sorting, and what is about the same.

    [Rule] static Facts<TableCommand> Sorts(Table<Finishing> all) => from one in all.Rows where IsSorted(one.Way) select new TableCommand(one, one.Last, SortedAll, CommandKind.Sort);

    [Rule]
    static Facts<TableArgument> SortsWords(Table<Finishing> all) =>
        from one in all.Rows
        where IsSorted(one.Way)
        from slot in one.In.Slots.Part(FirstWord(one.Fact), (one.IsSortedByOne ? 1 : WordsOf(one.Fact)) + 1 - FirstWord(one.Fact)).Rows
        select new TableArgument(one, one.Last, SortedAll, Parameter.SortWords, 0, slot.Number + 1, Hand.Column(WordOf(one, slot.Number)), false);

    [Rule]
    static Facts<TableArgument> SortsBy(Table<Finishing> all) =>
        from one in all.Rows
        where IsSorted(one.Way)
        from slot in one.In.Slots.Part(1, 2).Rows
        select new TableArgument(one, one.Last, SortedAll, Parameter.SortWords + slot.Number, 0, 0, slot.Number == 1 ? Hand.Count(RowsOf(one)) : Hand.NewColumn(Stored.Narrow), false);

    /// <summary>Whether rows are divided by the words of their key, or by all: for sets what is a member once, and otherwise whether there are two values.</summary>
    static bool IsDivided(Ref<Finishing> of, int number) => number == DividedKeys ? of.Way == FinishingWay.Sorted : IsSet(of.Way) || (of.Way == FinishingWay.Sorted && of.Fact.Combine == Combining.Only);

    [Rule]
    static Facts<TableCommand> Divides(Table<Finishing> all) =>
        from one in all.Rows from slot in one.In.Slots.Part(DividedKeys, 2).Rows where IsDivided(one, slot.Number) select new TableCommand(one, one.Last, slot.Number, CommandKind.Divide);

    [Rule]
    static Facts<TableArgument> DividesWords(Table<TableCommand> commands) =>
        from command in commands
        where command.Do == CommandKind.Divide && command.Number is DividedKeys or DividedAll
        let fact = command.Of.Fact
        from slot in command.Of.In.Slots.Part(FirstWord(fact), (command.Number == DividedKeys ? (int)fact.WordsOfKey : WordsOf(fact)) + 1 - FirstWord(fact)).Rows
        select new TableArgument(command.Of, command.Step, command.Number, Parameter.DivideWords, 0, slot.Number + 1, Hand.Column(WordOf(command.Of, slot.Number)), false);

    static Handed ArgumentOfDivide(Label order, Label rows, int number) => number switch { 1 => Hand.Column(order), 2 => Hand.Count(rows), 3 => Hand.NewCount(), _ => Hand.NewColumn(Stored.Narrow) };

    [Rule]
    static Facts<TableArgument> DividesBy(Table<TableCommand> commands) =>
        from command in commands
        where command.Do == CommandKind.Divide
        from slot in command.Of.In.Slots.Part(1, 4).Rows
        select new TableArgument(
            command.Of, command.Step, command.Number, Parameter.DivideWords + slot.Number, 0, 0,
            command.Number == DividedSets ? ArgumentOfDivide(Labels.RowNumber(), At(command.Of, Parameter.DivideGroups, DividedAll, 0), slot.Number)
            : ArgumentOfDivide(At(command.Of, Parameter.SortOrder, SortedAll, 0), RowsOf(command.Of), slot.Number), false);

    [Rule]
    static Facts<TableCommand> Requires(Table<Finishing> all) => from one in all.Rows where one.Way == FinishingWay.Sorted && one.Fact.Combine == Combining.Only select new TableCommand(one, one.Last, Required, CommandKind.MustEqual);

    [Rule]
    static Facts<TableArgument> RequiresBy(Table<Finishing> all) =>
        from one in all.Rows
        where one.Way == FinishingWay.Sorted && one.Fact.Combine == Combining.Only
        from slot in one.In.Slots.Part(0, 3).Rows
        select new TableArgument(
            one, one.Last, Required, Parameter.MustEqualExpected + slot.Number, 0, 0,
            slot.Number == 2 ? Hand.Said(Giving.TwoValues) : Hand.Count(At(one, Parameter.DivideGroups, slot.Number == 0 ? DividedKeys : DividedAll, 0)), slot.Number == 2);

    [Rule] static Facts<TableCommand> Picks(Table<Finishing> all) => from one in all.Rows where IsSorted(one.Way) select new TableCommand(one, one.Last, Picked, CommandKind.Pick);

    static Handed ArgumentOfPick(Ref<Finishing> of, int divided, bool isLast, int number) => number switch
    {
        0 => Hand.Column(At(of, Parameter.SortOrder, SortedAll, 0)),
        1 => Hand.Column(At(of, Parameter.DivideStart, divided, 0)),
        2 => Hand.Count(At(of, Parameter.DivideGroups, divided, 0)),
        3 => isLast ? Hand.Flag(true) : Hand.Flag(false),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    [Rule]
    static Facts<TableArgument> PicksBy(Table<Finishing> all) =>
        from one in all.Rows
        where IsSorted(one.Way)
        from slot in one.In.Slots.Part(0, 5).Rows
        select new TableArgument(
            one, one.Last, Picked, Parameter.PickOrder + slot.Number, 0, 0,
            ArgumentOfPick(one, IsSet(one.Way) ? DividedAll : DividedKeys, one.Way == FinishingWay.Sorted && one.Fact.Combine is Combining.Max or Combining.Any, slot.Number), false);

    // Taking rows. Each command is said by its number.

    static Label RowsTaken(Ref<Finishing> of, int number) => number switch
    {
        TakenAll when of.Way == FinishingWay.Sorted => At(of, Parameter.DivideGroups, DividedKeys, 0),
        TakenAll when of.Way == FinishingWay.SortedSet => At(of, Parameter.DivideGroups, DividedAll, 0),
        TakenAll or MembersOf => At(of, Parameter.ExpandExpanded, ExpandedSets, 0),
        TakenKeys => At(of, Parameter.DivideGroups, DividedAll, 0),
        _ => At(of, Parameter.KeepKept, KeptUnknown, 0),
    };

    static Label IndexTaken(Ref<Finishing> of, int number) => number switch
    {
        TakenAll when of.Way == FinishingWay.LimitedSet => At(of, Parameter.TakeTo, MembersOf, 1),
        TakenAll or TakenKeys => At(of, Parameter.PickRow, Picked, 0),
        MembersOf => At(of, Parameter.ExpandRow, ExpandedSets, 0),
        StartsOfUnknown => At(of, Parameter.KeepIndex, KeptUnknown, 0),
        MembersOfUnknown => At(of, Parameter.TakeTo, StartsOfUnknown, 1),
        _ => At(of, Parameter.TakeTo, MembersOfUnknown, 1),
    };

    static bool IsTaken(Ref<Finishing> of, int number) => number switch
    {
        TakenAll => IsSorted(of.Way),
        TakenKeys => IsSet(of.Way),
        MembersOf or StartsOfUnknown or MembersOfUnknown or KeysOfUnknown => of.Way == FinishingWay.LimitedSet,
        _ => false,
    };

    [Rule]
    static Facts<TableCommand> Takes(Table<Finishing> all) =>
        from one in all.Rows from slot in one.In.Slots.Part(TakenKeys, KeysOfUnknown - TakenKeys + 1).Rows where IsTaken(one, slot.Number) select new TableCommand(one, one.Last, slot.Number, CommandKind.Take);

    [Rule]
    static Facts<TableArgument> TakesBy(Table<TableCommand> commands) =>
        from command in commands
        where command.Do == CommandKind.Take
        from slot in command.Of.In.Slots.Part(0, 2).Rows
        select new TableArgument(
            command.Of, command.Step, command.Number, Parameter.TakeIndex + slot.Number, 0, 0,
            slot.Number == 0 ? Hand.Column(IndexTaken(command.Of, command.Number)) : Hand.Count(RowsTaken(command.Of, command.Number)), false);

    static bool TakesColumn(Ref<Finishing> of, int number, bool isKey) => number == TakenAll ? isKey || !IsSum(of) : number == KeysOfUnknown && isKey;

    [Rule]
    static Facts<TableArgument> TakesColumns(Table<TableCommand> commands, Table<FactColumn> columns) =>
        from command in commands
        where command.Do == CommandKind.Take && command.Number is TakenAll or KeysOfUnknown
        join column in columns on command.Of equals column.Of
        where TakesColumn(command.Of, command.Number, column.IsKey)
        from slot in command.Of.In.Slots.Part(2, 2).Rows
        select new TableArgument(
            command.Of, command.Step, command.Number, Parameter.TakeIndex + slot.Number, 0, column.Part, slot.Number == 2 ? Hand.Column(ColumnOf(command.Of, column.Part)) : Hand.NewColumn(column.As), false);

    /// <summary>The place of a depth is after those of all columns.</summary>
    const int DepthPart = 1 << 20;

    [Rule]
    static Facts<TableArgument> TakesDepth(Table<TableCommand> commands) =>
        from command in commands
        where command.Do == CommandKind.Take && command.Number == TakenAll && command.Of.Fact.Nesting > 0
        from slot in command.Of.In.Slots.Part(2, 2).Rows
        select new TableArgument(
            command.Of, command.Step, command.Number, Parameter.TakeIndex + slot.Number, 0, DepthPart, slot.Number == 2 ? Hand.Column(WordOf(command.Of, 0)) : Hand.NewColumn(Stored.Narrow), false);

    // Where the words of a key are, for each set.
    [Rule]
    static Facts<TableArgument> TakesKeys(Table<Finishing> all) =>
        from one in all.Rows
        where IsSet(one.Way)
        from slot in one.In.Slots.Part(1, (int)one.Fact.WordsOfKey).Rows
        select new TableArgument(one, one.Last, TakenKeys, Parameter.TakeFrom, 0, slot.Number, Hand.Column(WordOf(one, slot.Number)), false);

    [Rule]
    static Facts<TableArgument> TakesKeysTo(Table<Finishing> all) =>
        from one in all.Rows
        where IsSet(one.Way)
        from slot in one.In.Slots.Part(1, (int)one.Fact.WordsOfKey).Rows
        select new TableArgument(one, one.Last, TakenKeys, Parameter.TakeTo, 0, slot.Number, Hand.NewColumn(Stored.Narrow), false);

    static Label OneTaken(Ref<Finishing> of, int number) => number == StartsOfUnknown ? At(of, Parameter.DivideStart, DividedSets, 0) : At(of, Parameter.PickRow, Picked, 0);

    [Rule]
    static Facts<TableArgument> TakesOne(Table<TableCommand> commands) =>
        from command in commands
        where command.Do == CommandKind.Take && command.Number is MembersOf or StartsOfUnknown or MembersOfUnknown
        from slot in command.Of.In.Slots.Part(2, 2).Rows
        select new TableArgument(command.Of, command.Step, command.Number, Parameter.TakeIndex + slot.Number, 0, 1, slot.Number == 2 ? Hand.Column(OneTaken(command.Of, command.Number)) : Hand.NewColumn(Stored.Narrow), false);

    [Rule] static Facts<TableCommand> Sums(Table<Finishing> all) => from one in all.Rows where one.Way == FinishingWay.Sorted && IsSum(one) select new TableCommand(one, one.Last, Totalled, CommandKind.GroupTotal);

    static Handed ArgumentOfSum(Ref<Finishing> of, int number) => number switch
    {
        0 => Hand.Column(ColumnOf(of, Labels.PartOf(of.Fact.Keys, 0))),
        1 => Hand.Column(At(of, Parameter.SortOrder, SortedAll, 0)),
        2 => Hand.Count(RowsOf(of)),
        3 => Hand.Column(At(of, Parameter.DivideStart, DividedKeys, 0)),
        4 => Hand.Count(At(of, Parameter.DivideGroups, DividedKeys, 0)),
        _ => Hand.NewColumn(Stored.Wide),
    };

    [Rule]
    static Facts<TableArgument> SumsBy(Table<Finishing> all) =>
        from one in all.Rows
        where one.Way == FinishingWay.Sorted && IsSum(one)
        from slot in one.In.Slots.Part(0, 6).Rows
        select new TableArgument(one, one.Last, Totalled, Parameter.GroupTotalValue + slot.Number, 0, 0, ArgumentOfSum(one, slot.Number), false);

    // Sets. Members of one follow each other, so where each begins is found by its key, and one with too many members keeps none.

    [Rule] static Facts<TableCommand> DividesSets(Table<Finishing> all) => from one in all.Rows where IsSet(one.Way) select new TableCommand(one, one.Last, DividedSets, CommandKind.Divide);

    [Rule]
    static Facts<TableArgument> DividesSetsWords(Table<Finishing> all) =>
        from one in all.Rows
        where IsSet(one.Way)
        from slot in one.In.Slots.Part(1, (int)one.Fact.WordsOfKey).Rows
        select new TableArgument(one, one.Last, DividedSets, Parameter.DivideWords, 0, slot.Number, Hand.Column(At(one, Parameter.TakeTo, TakenKeys, slot.Number)), false);

    static Label SetsOf(Ref<Finishing> of) => At(of, Parameter.DivideGroups, DividedSets, 0);

    [Rule] static Facts<TableRunning> Sizes(Table<Finishing> all) => from one in all.Rows where one.Way == FinishingWay.LimitedSet select new TableRunning(one, one.Last, Sized, CommandKind.Apply, KernelForm.Each, SetsOf(one), Task.GiveSizes, 0);

    // Whether it is unknown, how many members are kept, and the same with 64 bits.
    [Rule]
    static Facts<TableWrites> SizesWritten(Table<Finishing> all) =>
        from one in all.Rows where one.Way == FinishingWay.LimitedSet from slot in one.In.Slots.Part(1, 3).Rows select new TableWrites(one, Sized, slot.Number, slot.Number == 3 ? Stored.Wide : Stored.Narrow);

    [Rule] static Facts<TableCommand> ExpandsSets(Table<Finishing> all) => from one in all.Rows where one.Way == FinishingWay.LimitedSet select new TableCommand(one, one.Last, ExpandedSets, CommandKind.Expand);

    static Handed ArgumentOfExpand(Ref<Finishing> of, int number) => number switch
    {
        0 => Hand.Column(At(of, Parameter.DivideStart, DividedSets, 0)),
        1 => Hand.Column(At(of, Parameter.ApplyWrites, Sized, 2)),
        2 => Hand.Count(SetsOf(of)),
        3 => Hand.NewCount(),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    [Rule]
    static Facts<TableArgument> ExpandsSetsBy(Table<Finishing> all) =>
        from one in all.Rows
        where one.Way == FinishingWay.LimitedSet
        from slot in one.In.Slots.Part(0, 6).Rows
        select new TableArgument(one, one.Last, ExpandedSets, Parameter.ExpandStart + slot.Number, 0, 0, ArgumentOfExpand(one, slot.Number), false);

    [Rule] static Facts<TableCommand> KeepsUnknown(Table<Finishing> all) => from one in all.Rows where one.Way == FinishingWay.LimitedSet select new TableCommand(one, one.Last, KeptUnknown, CommandKind.Keep);

    [Rule]
    static Facts<TableArgument> KeepsUnknownBy(Table<Finishing> all) =>
        from one in all.Rows
        where one.Way == FinishingWay.LimitedSet
        from slot in one.In.Slots.Part(0, 4).Rows
        select new TableArgument(one, one.Last, KeptUnknown, Parameter.KeepFlags + slot.Number, 0, 0, ArgumentOfKeep(At(one, Parameter.ApplyWrites, Sized, 1), SetsOf(one), slot.Number), false);

    [Rule]
    static Facts<TableCommand> TotalsBefore(Table<Finishing> all) => from one in all.Rows where one.Way == FinishingWay.LimitedSet && one.IsRead select new TableCommand(one, one.Last, BeforeSets, CommandKind.RunningTotal);

    [Rule]
    static Facts<TableArgument> TotalsBeforeBy(Table<Finishing> all) =>
        from one in all.Rows
        where one.Way == FinishingWay.LimitedSet && one.IsRead
        from slot in one.In.Slots.Part(0, 3).Rows
        select new TableArgument(
            one, one.Last, BeforeSets, Parameter.RunningTotalAmount + slot.Number, 0, 0,
            slot.Number == 0 ? Hand.Column(At(one, Parameter.ApplyWrites, Sized, 3)) : slot.Number == 1 ? Hand.Count(SetsOf(one)) : Hand.NewColumn(Stored.Wide), false);

    // For each set: its row's key, where its members are in the final table, and how many there are.
    [Rule]
    static Facts<TableRunning> SetsFound(Table<Finishing> all) => from one in all.Rows where IsSet(one.Way) && one.IsRead select new TableRunning(one, one.Last, Lists, CommandKind.Apply, KernelForm.Each, SetsOf(one), Task.GiveLists, 0);

    [Rule] static Facts<TableWrites> SetsWritten(Table<Finishing> all) => from one in all.Rows where IsSet(one.Way) && one.IsRead from slot in one.In.Slots.Part(1, 3).Rows select new TableWrites(one, Lists, slot.Number, Stored.Narrow);

    // At most one for each row. A processor puts each candidate at its row and keeps the best. A graphics card merges them into a table that is
    // empty, which does the same with many threads, and then goes over the rows for those that have one.

    static GrownCombine CombineOf(Ref<Declared> fact) =>
        fact.Combine == Combining.Only ? GrownCombine.Only : fact.Columns.Count == fact.Keys ? GrownCombine.None : fact.Combine is Combining.Any or Combining.Max ? GrownCombine.Largest : GrownCombine.Smallest;

    [Rule]
    static Facts<TableCommand> Settles(Table<Finishing> all) =>
        from one in all.Rows
        where one.Way == FinishingWay.ByRow
        select new TableCommand(one, one.Last, one.In.Target == Target.Cpu ? SettledAll : MergedAll, one.In.Target == Target.Cpu ? CommandKind.Settle : CommandKind.Merge);

    static Handed ArgumentOfSettle(Ref<Finishing> of, int number) => number switch
    {
        0 => Hand.Count(RowsOf(of)),
        3 => Hand.Combine(CombineOf(of.Fact)),
        4 => Hand.Count(KeyRows(of)),
        5 => Hand.NewCount(),
        7 => of.IsRead ? Hand.NewColumn(Stored.Narrow) : Hand.Number(-1),
        8 => Hand.Said(Giving.TwoValues),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<TableArgument> SettlesBy(Table<TableCommand> commands) =>
        from command in commands
        where command.Do == CommandKind.Settle
        from slot in command.Of.In.Slots.Part(0, 9).Rows
        let value = ArgumentOfSettle(command.Of, slot.Number)
        where value.Is != Giving.Nothing
        select new TableArgument(command.Of, command.Step, command.Number, Parameter.SettleRows + slot.Number, 0, 0, value, slot.Number == 8);

    /// <summary>
    /// A number for the growing table that no repeat gives one of its own.
    /// </summary>
    const int Grown = 1_000_000;

    static Handed ArgumentOfMerge(Ref<Finishing> of, int number) => number switch
    {
        0 => Hand.Number(Grown + of.Fact.Number),
        1 => Hand.Number((int)of.Fact.WordsOfKey),
        2 => Hand.Number((int)of.Fact.WordsOfFact - (int)of.Fact.WordsOfKey),
        3 => Hand.Combine(CombineOf(of.Fact)),
        4 or 5 => Hand.Number(0),
        6 => Hand.Count(KeyRows(of)),
        7 => Hand.Count(RowsOf(of)),
        10 or 16 or 18 => Hand.NewCount(),
        12 or 17 or 19 => Hand.NewColumn(Stored.Narrow),
        13 or 14 or 15 or 22 or 24 => Hand.Number(-1),
        20 => Hand.Said(Giving.TwoValues),
        21 => Hand.Said(Giving.TooDeep),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<TableArgument> MergesBy(Table<TableCommand> commands) =>
        from command in commands
        where command.Do == CommandKind.Merge
        from slot in command.Of.In.Slots.Part(0, 25).Rows
        let value = ArgumentOfMerge(command.Of, slot.Number)
        where value.Is != Giving.Nothing
        select new TableArgument(command.Of, command.Step, command.Number, Parameter.MergeFact + slot.Number, 0, 0, value, slot.Number is 20 or 21);

    [Rule]
    static Facts<TableArgument> SettlesFrom(Table<TableCommand> commands, Table<FactColumn> columns) =>
        from command in commands
        where command.Do is CommandKind.Settle or CommandKind.Merge
        join column in columns on command.Of equals column.Of
        select new TableArgument(
            command.Of, command.Step, command.Number, command.Do == CommandKind.Settle ? Parameter.SettleFrom : Parameter.MergeFrom, 0, column.Part, Hand.Column(ColumnOf(command.Of, column.Part)), false);

    [Rule]
    static Facts<TableArgument> SettlesTo(Table<TableCommand> commands, Table<FactColumn> columns) =>
        from command in commands
        where command.Do is CommandKind.Settle or CommandKind.Merge
        join column in columns on command.Of equals column.Of
        select new TableArgument(command.Of, command.Step, command.Number, command.Do == CommandKind.Settle ? Parameter.SettleTo : Parameter.MergeKnown, 0, column.Part, Hand.NewColumn(column.As), false);

    [Rule]
    static Facts<TableArgument> SettlesWords(Table<TableCommand> commands) =>
        from command in commands
        where command.Do is CommandKind.Settle or CommandKind.Merge && HasWords(command.Of)
        from slot in command.Of.In.Slots.Part(1, WordsOf(command.Of.Fact)).Rows
        where slot.Number > FirstNeeded(command.Of)
        select new TableArgument(command.Of, command.Step, command.Number, command.Do == CommandKind.Settle ? Parameter.SettleWords : Parameter.MergeWords, 0, slot.Number, Hand.Column(WordOf(command.Of, slot.Number)), false);

    // Where there must be only one value, it says itself whether it is another one.
    [Rule]
    static Facts<TableArgument> SettlesValues(Table<TableCommand> commands, Table<FactColumn> columns) =>
        from command in commands
        where command.Do == CommandKind.Settle && !HasWords(command.Of)
        join column in columns on command.Of equals column.Of
        where !column.IsKey
        select new TableArgument(command.Of, command.Step, command.Number, Parameter.SettleWords, 0, column.Part, Hand.Column(ColumnOf(command.Of, column.Part)), false);

    [Rule]
    static Facts<TableArgument> MergesHeld(Table<TableCommand> commands) =>
        from command in commands
        where command.Do == CommandKind.Merge
        from slot in command.Of.In.Slots.Part(1, (int)command.Of.Fact.WordsOfFact).Rows
        select new TableArgument(
            command.Of, command.Step, command.Number, Parameter.MergeHeld, 0, slot.Number, slot.Number > command.Of.Fact.WordsOfKey ? Hand.NewColumn(Stored.Narrow) : Hand.Number(-1), false);

    static bool IsOrdered(Ref<Finishing> of) => (of.Way == FinishingWay.ByRow && of.In.Target != Target.Cpu) || of.Way == FinishingWay.ScatteredSome;

    [Rule]
    static Facts<TableRunning> Orders(Table<Finishing> all) =>
        from one in all.Rows
        where IsOrdered(one)
        let kind = one.In.Target == Target.Cuda ? CommandKind.Compact : CommandKind.Emplace
        select new TableRunning(one, one.Last, Ordered, kind, kind == CommandKind.Compact ? KernelForm.Compact : KernelForm.Storing, KeyRows(one), Task.GiveInOrder, 0);

    [Rule]
    static Facts<TableRunning> OrdersCounted(Table<Finishing> all) =>
        from one in all.Rows where IsOrdered(one) && one.In.Target == Target.WebGpu select new TableRunning(one, one.Last, OrderedSizes, CommandKind.Apply, KernelForm.Counting, KeyRows(one), Task.GiveInOrder, 0);

    [Rule] static Facts<TableWrites> OrdersSizes(Table<Finishing> all) => from one in all.Rows where IsOrdered(one) && one.In.Target == Target.WebGpu select new TableWrites(one, OrderedSizes, 1, Stored.Narrow);

    [Rule] static Facts<TableWrites> OrdersColumns(Table<FactColumn> columns) => from column in columns where IsOrdered(column.Of) select new TableWrites(column.Of, Ordered, column.Part, column.As);

    // A value for each row goes to the place of its row, and nothing is looked at again. Where rows have none, the number of the part's row goes
    // there instead, and -1 to the others, and the kernel that leaves those out takes each value from the part.

    [Rule]
    static Facts<ColumnsBeforeIn> Ranks(Table<FactColumn> columns, Table<FactColumn> others) =>
        from column in columns.Rows where column.Of.Way == FinishingWay.Scattered join other in others.Rows on column.Of equals other.Of where other.Part < column.Part select new ColumnsBeforeIn(column, 1);

    static int ScatteredAs(Ref<FactColumn> column) => ScatteredFrom + (int)column.ColumnsBeforeIn;

    [Rule]
    static Facts<TableCommand> Scatters(Table<FactColumn> columns) =>
        from column in columns.Rows where column.Of.Way == FinishingWay.Scattered select new TableCommand(column.Of, column.Of.Last, ScatteredAs(column), CommandKind.Scatter);

    /// <summary>The key is the row itself, so that column is the numbers of the rows.</summary>
    static Handed ArgumentOfScatter(Ref<FactColumn> column, int number) => number switch
    {
        0 => Hand.Column(column.IsKey ? Labels.RowNumber() : ColumnOf(column.Of, Labels.PartOf(0, 0))),
        1 => Hand.Column(column.IsKey ? Labels.RowNumber() : ColumnOf(column.Of, column.Part)),
        // The part has one row for each, but it is its own columns that are read, so its own count says how many there are.
        2 => Hand.Count(column.IsKey ? KeyRows(column.Of) : RowsOf(column.Of)),
        3 => Hand.Count(KeyRows(column.Of)),
        4 => Hand.NewColumn(column.As),
        6 => Hand.Flag(true),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<TableArgument> ScattersBy(Table<FactColumn> columns) =>
        from column in columns.Rows
        where column.Of.Way == FinishingWay.Scattered
        from slot in column.Of.In.Slots.Part(0, 7).Rows
        let value = ArgumentOfScatter(column, slot.Number)
        where value.Is != Giving.Nothing
        select new TableArgument(column.Of, column.Of.Last, ScatteredAs(column), Parameter.ScatterAt + slot.Number, 0, 0, value, false);

    [Rule] static Facts<TableCommand> Marks(Table<Finishing> all) => from one in all.Rows where one.Way == FinishingWay.ScatteredSome select new TableCommand(one, one.Last, MergedAll, CommandKind.Scatter);

    static Handed ArgumentOfMark(Ref<Finishing> of, int number) => number switch
    {
        0 => Hand.Column(ColumnOf(of, Labels.PartOf(0, 0))),
        1 => Hand.Column(Labels.RowNumber()),
        2 => Hand.Count(RowsOf(of)),
        3 => Hand.Count(KeyRows(of)),
        4 => Hand.NewColumn(Stored.Narrow),
        5 => Hand.Number(-1),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<TableArgument> MarksBy(Table<Finishing> all) =>
        from one in all.Rows
        where one.Way == FinishingWay.ScatteredSome
        from slot in one.In.Slots.Part(0, 6).Rows
        select new TableArgument(one, one.Last, MergedAll, Parameter.ScatterAt + slot.Number, 0, 0, ArgumentOfMark(one, slot.Number), false);

    // Where the table is.

    static Label RowsFinished(Ref<Finishing> of) => of.Way switch
    {
        FinishingWay.AsItIs => new(Parameter.PartRows, PartOf(of, 0), 0),
        FinishingWay.ByPlace => At(of, Parameter.KeepKept, Kept, 0),
        FinishingWay.InPlace => Labels.Never(),
        FinishingWay.ByRow when of.In.Target == Target.Cpu => At(of, Parameter.SettleMade, SettledAll, 0),
        FinishingWay.ByRow or FinishingWay.ScatteredSome => MadeInOrder(of),
        FinishingWay.Scattered => KeyRows(of),
        FinishingWay.Sorted => At(of, Parameter.DivideGroups, DividedKeys, 0),
        FinishingWay.SortedSet => At(of, Parameter.DivideGroups, DividedAll, 0),
        _ => At(of, Parameter.ExpandExpanded, ExpandedSets, 0),
    };

    static Label MadeInOrder(Ref<Finishing> of) => At(of, of.In.Target == Target.WebGpu ? Parameter.EmplaceMade : of.In.Target == Target.Cuda ? Parameter.CompactMade : Parameter.ProduceMade, Ordered, 0);

    static Label ColumnFinished(Ref<Finishing> of, int part, bool isKey) => of.Way switch
    {
        FinishingWay.AsItIs => new(Parameter.PartColumn, PartOf(of, 0), part),
        FinishingWay.ByPlace => isKey ? At(of, Parameter.KeepIndex, Kept, 0) : At(of, Parameter.ApplyWrites, ReadAll, part),
        FinishingWay.ByRow when of.In.Target == Target.Cpu => At(of, Parameter.SettleTo, SettledAll, part),
        FinishingWay.ByRow or FinishingWay.ScatteredSome => At(of, of.In.Target == Target.WebGpu ? Parameter.EmplaceWrites : Parameter.CompactWrites, Ordered, part),
        _ => !isKey && IsSum(of) ? At(of, Parameter.GroupTotalTotal, Totalled, 0) : At(of, Parameter.TakeTo, TakenAll, part),
    };

    // A fact that a closure finds is put together with what the closure found once it is finished, and goes by what that makes: its rows and
    // columns are those, and it has no index. Such facts are said here, and the rules that name a finished table give way for them.
    [Rule]
    static Facts<IsJoinedToClosure> ToClosures(Table<Finishing> all, Table<Closure> closures, Table<FindsClosure> found) =>
        from one in all.Rows
        join closure in closures.Rows on new { one.In, one.Fact } equals new { closure.In, closure.Fact }
        where closure.Step + 1 == one.Last
        join finds in found on new { closure.In, closure.Step } equals new { finds.In, finds.Step }
        select new IsJoinedToClosure(one);

    // Putting together comes after all else that finishes the tables of a step.
    const int PutTogether = 1100;

    static Label Found(Ref<Closure> one, int place) => new(
        one.At == ClosureAt.BeforeLoop ? Parameter.CloseClosure : one.In.Target == Target.Cuda ? Parameter.FlowClosure : Parameter.AdvanceClosure,
        one.At == ClosureAt.BeforeLoop ? Times.AfterNodes(3, one.Step, 15) : Repeating.Loop(one.Step), place);

    [Rule]
    static Facts<TableCommand> PutsTogether(Table<Finishing> all) => from one in all.Rows where one.IsJoinedToClosure select new TableCommand(one, one.Last, PutTogether, CommandKind.Concat);

    // How many rows either has, their columns, how many all are, and the columns that they become.
    [Rule]
    static Facts<TableArgument> PutsTogetherRows(Table<Finishing> all, Table<Closure> closures) =>
        from one in all.Rows
        where one.IsJoinedToClosure
        join closure in closures.Rows on new { one.In, one.Fact } equals new { closure.In, closure.Fact }
        from slot in one.In.Slots.Part(0, 3).Rows
        select new TableArgument(
            one, one.Last, PutTogether, slot.Number == 2 ? Parameter.ConcatTotal : Parameter.ConcatRows, 0, slot.Number == 2 ? 0 : slot.Number + 1,
            slot.Number == 0 ? Hand.Count(RowsFinished(one)) : slot.Number == 1 ? Hand.Count(Found(closure, 10)) : Hand.NewCount(), false);

    [Rule]
    static Facts<TableArgument> PutsTogetherLists(Table<Finishing> all) =>
        from one in all.Rows
        where one.IsJoinedToClosure
        from slot in one.In.Slots.Part(0, 2).Rows
        select new TableArgument(one, one.Last, PutTogether, Parameter.ConcatFrom, slot.Number, 0, Hand.Said(Giving.List), false);

    [Rule]
    static Facts<TableArgument> PutsTogetherFinished(Table<FactColumn> columns) =>
        from column in columns.Rows
        where column.Of.IsJoinedToClosure
        select new TableArgument(
            column.Of, column.Of.Last, PutTogether, Parameter.ConcatFrom, 0, (column.Part - 1) / 64 + 1, Hand.Column(ColumnFinished(column.Of, column.Part, column.IsKey)), false);

    [Rule]
    static Facts<TableArgument> PutsTogetherFound(Table<Finishing> all, Table<Closure> closures) =>
        from one in all.Rows
        where one.IsJoinedToClosure
        join closure in closures.Rows on new { one.In, one.Fact } equals new { closure.In, closure.Fact }
        from slot in one.In.Slots.Part(0, 4).Rows
        select new TableArgument(
            one, one.Last, PutTogether, slot.Number < 2 ? Parameter.ConcatFrom : Parameter.ConcatTo, slot.Number < 2 ? 1 : 0, slot.Number % 2 + 1,
            slot.Number < 2 ? Hand.Column(Found(closure, 11 + slot.Number)) : Hand.NewColumn(Stored.Narrow), false);

    [Rule]
    static Facts<AlsoCalled> RowsTogether(Table<Finishing> all) =>
        from one in all.Rows where one.IsJoinedToClosure select new AlsoCalled(one.In, new Label(Parameter.TableRows, one.Fact.Number, 0), At(one, Parameter.ConcatTotal, PutTogether, 0));

    [Rule]
    static Facts<AlsoCalled> ColumnsTogether(Table<FactColumn> columns) =>
        from column in columns.Rows
        where column.Of.IsJoinedToClosure
        select new AlsoCalled(
            column.Of.In, new Label(Parameter.TableColumn, column.Of.Fact.Number, column.Part), At(column.Of, Parameter.ConcatTo, PutTogether, (column.Part - 1) / 64 + 1));

    [Rule] static Facts<AlsoCalled> RowsAre(Table<Finishing> all) => from one in all.Rows where !one.IsJoinedToClosure select new AlsoCalled(one.In, new Label(Parameter.TableRows, one.Fact.Number, 0), RowsFinished(one));

    [Rule]
    static Facts<AlsoCalled> ColumnsAre(Table<FactColumn> columns) =>
        from column in columns.Rows
        where HasTable(column.Of) && !column.Of.IsJoinedToClosure
        select new AlsoCalled(
            column.Of.In, new Label(Parameter.TableColumn, column.Of.Fact.Number, column.Part),
            column.Of.Way == FinishingWay.Scattered ? At(column.Of, Parameter.ScatterResult, ScatteredAs(column), 0) : ColumnFinished(column.Of, column.Part, column.IsKey));

    [Rule]
    static Facts<AlsoCalled> DepthsAre(Table<Finishing> all) =>
        from one in all.Rows where IsSorted(one.Way) && one.Fact.Nesting > 0 select new AlsoCalled(one.In, new Label(Parameter.TableNesting, one.Fact.Number, 0), At(one, Parameter.TakeTo, TakenAll, DepthPart));

    [Rule]
    static Facts<AlsoCalled> UnknownAre(Table<Finishing> all) =>
        from one in all.Rows where one.Way == FinishingWay.LimitedSet select new AlsoCalled(one.In, new Label(Parameter.TableUnknownRows, one.Fact.Number, 0), At(one, Parameter.KeepKept, KeptUnknown, 0));

    [Rule]
    static Facts<AlsoCalled> UnknownKeysAre(Table<FactColumn> columns) =>
        from column in columns
        where column.Of.Way == FinishingWay.LimitedSet && column.IsKey
        select new AlsoCalled(column.Of.In, new Label(Parameter.TableUnknown, column.Of.Fact.Number, column.Part), At(column.Of, Parameter.TakeTo, KeysOfUnknown, column.Part));

    // How it is found by a row.

    static bool IsIndexed(Ref<Finishing> of) => of.IsRead && (of.Way is FinishingWay.AsItIs or FinishingWay.ByPlace or FinishingWay.Sorted || IsOrdered(of) || IsSet(of.Way));

    [Rule] static Facts<TableCommand> Finds(Table<Finishing> all) => from one in all.Rows where IsIndexed(one) select new TableCommand(one, one.Last, Indexed, CommandKind.Scatter);

    [Rule] static Facts<TableCommand> FindsCounts(Table<Finishing> all) => from one in all.Rows where IsIndexed(one) && IsSet(one.Way) select new TableCommand(one, one.Last, IndexedCounts, CommandKind.Scatter);

    static Handed ArgumentOfFind(Ref<Finishing> of, int command, int number) => number switch
    {
        0 => Hand.Column(IsSet(of.Way) ? At(of, Parameter.ApplyWrites, Lists, 1) : new Label(Parameter.TableColumn, of.Fact.Number, Labels.PartOf(0, 0))),
        1 => Hand.Column(!IsSet(of.Way) ? Labels.RowNumber() : At(of, Parameter.ApplyWrites, Lists, command == Indexed ? 2 : 3)),
        2 => Hand.Count(IsSet(of.Way) ? SetsOf(of) : RowsFinished(of)),
        3 => Hand.Count(KeyRows(of)),
        4 => Hand.NewColumn(Stored.Narrow),
        _ => Hand.Number(IsSet(of.Way) ? 0 : -1),
    };

    [Rule]
    static Facts<TableArgument> FindsBy(Table<TableCommand> commands) =>
        from command in commands
        where command.Number is Indexed or IndexedCounts
        from slot in command.Of.In.Slots.Part(0, 6).Rows
        select new TableArgument(command.Of, command.Step, command.Number, Parameter.ScatterAt + slot.Number, 0, 0, ArgumentOfFind(command.Of, command.Number, slot.Number), false);

    [Rule]
    static Facts<AlsoCalled> IndexIs(Table<Finishing> all) =>
        from one in all.Rows
        where !one.IsJoinedToClosure && (IsIndexed(one) || (one.IsRead && one.Way is FinishingWay.ByRow or FinishingWay.Scattered))
        select new AlsoCalled(
            one.In, new Label(IsSet(one.Way) ? Parameter.TableFirst : Parameter.TableIndex, one.Fact.Number, 0),
            IsIndexed(one) ? At(one, Parameter.ScatterResult, Indexed, 0) : one.Way == FinishingWay.Scattered ? At(one, Parameter.ScatterResult, ScatteredFrom, 0) : At(one, Parameter.SettleIndex, SettledAll, 0));

    // A set that is put in order has where the rows of each value of its first key begin, and how many there are.
    [Rule]
    static Facts<HasRuns> HaveRuns(Table<Finishing> all) => from one in all.Rows where IsIndexed(one) && IsSet(one.Way) select new HasRuns(one.Fact, one.In);

    [Rule]
    static Facts<AlsoCalled> CountIs(Table<Finishing> all) =>
        from one in all.Rows
        where IsIndexed(one) && IsSet(one.Way)
        select new AlsoCalled(one.In, new Label(Parameter.TableCount, one.Fact.Number, 0), At(one, Parameter.ScatterResult, IndexedCounts, 0));

    // As commands.

    [Rule] static Facts<TableCommand> Runs(Table<TableRunning> runs) => from run in runs.Rows select new TableCommand(run.Of, run.Step, run.Number, run.Do);

    [Rule] static Facts<Command> Commands(Table<TableCommand> all) => from one in all select new Command(one.Of.In, new Time(one.Step, PlaceOf(one.Of, one.Number), 0), one.Do, null);

    [Rule]
    static Facts<Argument> Arguments(Table<TableArgument> all) =>
        from one in all select new Argument(one.Of.In, new Time(one.Step, PlaceOf(one.Of, one.Number), 0), one.As, one.Item, 0, one.Place, one.Value, one.IsAboutTable ? one.Of.Fact : null);

    /// <summary>Both kernels of a command Emplace have one body.</summary>
    internal static Label BodyOf(Ref<TableRunning> run) => new(Parameter.ApplyKernel, PlaceOf(run.Of, run.Number == OrderedSizes ? Ordered : run.Number), 0);

    static Handed ArgumentOf(Ref<TableRunning> run, int number) => number switch
    {
        0 => Hand.Kernel(run.Form, BodyOf(run)),
        1 => Hand.Count(run.Rows),
        2 => run.Do == CommandKind.Apply ? Hand.Number(1) : Hand.ColumnsRead(),
        3 => run.Do == CommandKind.Apply ? Hand.ColumnsRead() : Hand.CountsRead(),
        4 => run.Do == CommandKind.Apply ? Hand.CountsRead() : run.Do == CommandKind.Compact ? Hand.NewCount() : run.Do == CommandKind.Emplace ? Hand.Column(At(run.Of, Parameter.ApplyWrites, OrderedSizes, 1)) : Hand.Nothing(),
        5 => run.Do == CommandKind.Emplace ? Hand.NewCount() : Hand.Nothing(),
        7 => run.Do == CommandKind.Emplace ? Hand.Flag(false) : Hand.Nothing(),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<TableArgument> Kernels(Table<TableRunning> runs) =>
        from run in runs.Rows
        from slot in run.Of.In.Slots.Part(0, 8).Rows
        let value = ArgumentOf(run, slot.Number)
        where value.Is != Giving.Nothing
        select new TableArgument(run.Of, run.Step, run.Number, Routing.KernelOf(run.Do) + slot.Number, 0, 0, value, false);

    [Rule]
    static Facts<TableArgument> Written(Table<TableWrites> writes, Table<TableRunning> runs) =>
        from one in writes
        join run in runs.Rows on new { one.Of, one.Number } equals new { run.Of, run.Number }
        select new TableArgument(one.Of, run.Step, one.Number, Routing.WritesOf(run.Do), 0, one.Place, Hand.NewColumn(one.As), false);
}
