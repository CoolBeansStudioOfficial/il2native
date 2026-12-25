using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What the command is given that makes a repeat at once: the tables of its facts with all that finds rows in them, how many rows there are to
// begin with, and how much room its tasks need.

/// <summary>A fact of such a repeat.</summary>
/// <param name="Item">Its place among those of the repeat, by which kernels name it.</param>
[Fact(Combine.Any)] public readonly partial record struct FlowFactOf(Ref<Partition> In, int Step, Ref<GrownFact> Fact, int Item);

/// <summary>What the kernels of such a repeat are written with for one of its facts.</summary>
/// <param name="Item">Its place among those of the repeat.</param>
/// <param name="IsBetter">Whether a card keeps the best of two of its values in one step. <paramref name="Best"/> is what the number then is.</param>
/// <param name="Held">How many words the record has places for that say which fact it is.</param>
/// <param name="Form">For a card: how a row of the fact is found.</param>
/// <param name="Words">How many words tell facts apart, and <paramref name="Columns"/> in how many columns they are.</param>
/// <param name="IsSet">Whether its rows are members of sets, which are listed by the row that they are members of.</param>
/// <param name="All">How many words say all of a fact.</param>
/// <param name="Compared">Of how many of its first columns a new one is given with the words.</param>
[Fact(Combine.Any)] public readonly partial record struct FlowShape(
    Ref<Partition> In, int Step, int Item, bool IsBetter, bool IsLeast, Primitive Best, long Held, FlowForm Form, long Words, long Columns, bool IsSet, long All, int Compared);

/// <summary>The words of a fact up to those of one of its columns.</summary>
[Fact(Combine.Sum)] public readonly partial record struct FlowWordsUpTo(Ref<FlowFactOf> Of, Ref<TableColumn> Column, long Number);

/// <summary>A word of a fact that is compared, by its number among all words, and the place of its column in the record.</summary>
[Fact(Combine.Any)] public readonly partial record struct FlowHeldWord(Ref<Partition> In, int Step, int Item, int Number, int Place);

/// <summary>A rule that counts what it makes: one that is told about, and of which some part is there. They are numbered from 1 on.</summary>
[Fact(Combine.Any)] public readonly partial record struct FlowCounting(Ref<Partition> In, int Step, Ref<Node> Rule);

[Fact(Combine.Sum)] public readonly partial record struct FlowCounted(Ref<Partition> In, int Step, Ref<Node> Rule, long Number);

/// <summary>Which of the uses of its fact it is, from 1 on. Rows that are known before are counted as one fact.</summary>
[Fact(Combine.Sum)] public readonly partial record struct FlowUseNumber(Ref<Driving> Drive, long Number);

/// <summary>A part of a rule, where it is among all.</summary>
/// <param name="Item">The fact whose new rows the rule reads, or -1 if it begins with rows that are known before.</param>
/// <param name="Use">Which of the uses of these it is, and <paramref name="Turn"/> which part of the use.</param>
[Fact(Combine.Any)] public readonly partial record struct FlowStageOf(Ref<Partition> In, int Step, int Item, int Use, int Turn, Ref<Node> Read, Label Body);

/// <summary>A row is found by its columns, by the hash of its words, or it is the one of the row that it is about.</summary>
public enum FlowForm { Keyed, Hashed, Placed }

[Fact(Combine.Sum)] public readonly partial record struct ColumnsOfIdentity(Ref<FlowFactOf> Of, long Number);

/// <summary>For CUDA: how many tasks a block keeps as usual and has room for, and how many words each has.</summary>
[Fact(Combine.Any)] public readonly partial record struct FlowTasks(Ref<Partition> In, int Step, int Usual, int Room, int Words);

/// <summary>How many words say all of a fact, and how many tell it apart.</summary>
[Fact(Combine.Sum)] public readonly partial record struct WordsOfAll(Ref<FlowFactOf> Of, long Number);

[Fact(Combine.Sum)] public readonly partial record struct WordsOfIdentity(Ref<FlowFactOf> Of, long Number);

/// <summary>How many ways rules begin with a new one of it.</summary>
[Fact(Combine.Sum)] public readonly partial record struct FlowUsesOf(Ref<FlowFactOf> Of, long Number);

/// <summary>Rows that a rule begins with which are known before.</summary>
[Fact(Combine.Any)] public readonly partial record struct FlowFirst(Ref<Partition> In, int Step, Ref<Node> Read);

/// <summary>A type of which two values can be different though the same is stored of them, or the other way around.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsInexact(Ref<Typed> Type);

[Fact(Combine.Any)] public readonly partial record struct HasInexact(Ref<Declared> Fact);

/// <summary>That the columns of a fact are what finds it, and not the words of its hash.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsFoundByColumns(Ref<FlowFactOf> Of);

/// <summary>The place of a part among those of its rule, from 1 on.</summary>
[Fact(Combine.Sum)] public readonly partial record struct TurnOfPart(Ref<FlowStretch> Of, long Number);

/// <summary>All parts with one number.</summary>
[Fact(Combine.Any)] public readonly partial record struct FlowRound(Ref<FlowRepeat> Of, int Number);

/// <summary>What some of them do: give facts, give rows to the next part, and let these be found one after another.</summary>
[Fact(Combine.Any)] public readonly partial record struct GivesFacts(Ref<FlowRound> Round);

[Fact(Combine.Any)] public readonly partial record struct GivesRows(Ref<FlowRound> Round);

[Fact(Combine.Any)] public readonly partial record struct GivesLists(Ref<FlowRound> Round);

[Fact(Combine.Max)] public readonly partial record struct MostParts(Ref<FlowRepeat> Of, int Number);

/// <summary>How many uses and how many sources of rows there are, together.</summary>
[Fact(Combine.Sum)] public readonly partial record struct FlowRoom(Ref<FlowRepeat> Of, long Number);

/// <summary>How many words say all of a fact.</summary>
[Fact(Combine.Sum)] public readonly partial record struct WordsOfRecord(Ref<FlowFactOf> Of, long Number);

[Fact(Combine.Max)] public readonly partial record struct MostWords(Ref<FlowRepeat> Of, long Number);

[Stage(
    Reads = [
        typeof(Partition), typeof(GrownFact), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(TableColumn), typeof(Slot),
        typeof(GrownOf), typeof(StillGrows), typeof(IsGrowingSet), typeof(BeginsAnew), typeof(FlowRepeat), typeof(FlowStretch), typeof(Driving), typeof(AsksForMembers), typeof(KeyWordsOf), typeof(ValueWordsOf), typeof(ReferenceList), typeof(IsLookedFor),
        typeof(Seek), typeof(WordsOfSide), typeof(RouteFrom), typeof(ComesFromSecond)],
    Rules = [typeof(Comparing)])]
public static class FlowTables
{
    // The fields of a table's record, in their order.

    internal const int Rows = 1, Candidates = 2, Columns = 3, Ready = 4, Slots = 5, Held = 6, IsKeyed = 7, Indexes = 8, Places = 9, Firsts = 10, Sizes = 11, Problem = 12, TooDeep = 13, Pending = 14, List = 15;

    // The places in the list of all columns: those of the fact, how deep it is nested, the next member of its set, its words, and what other hashes find.
    internal const int DepthAt = (1 << 12) + 1, NextAt = DepthAt + 1, WordsAt = 1 << 13, IndexesAt = WordsAt + (1 << 12);

    static bool IsCuda(Ref<Partition> partition) => partition.Target == Target.Cuda;

    static Time At(int step) => new(step, Repeating.Loop(step), 0);

    static Parameter Of(Ref<Partition> partition, int number) => (IsCuda(partition) ? Parameter.FlowKernel : Parameter.AdvanceKernel) + number;

    const int Given = 3, Facts = 7, Made = 8;

    [Rule]
    static Facts<FlowFactOf> All(Table<FlowRepeat> repeats) =>
        from repeat in repeats from fact in repeat.Grows.Rows select new FlowFactOf(repeat.In, repeat.Step, fact, repeat.Grows.IndexOf(fact) ?? 0);

    [Rule]
    static Facts<FlowUsesOf> Uses(Table<FlowFactOf> facts, Table<Driving> drives) =>
        from fact in facts.Rows
        join drive in drives.Rows on new { fact.In, fact.Step } equals new { drive.In, drive.Step }
        where drive.Loop == Flowing.AtOncePlace && !Beginning.IsAll(drive.Read) && drive.Read.GrownOf == fact.Fact
        select new FlowUsesOf(fact, 1);

    [Rule]
    static Facts<FlowFirst> Begun(Table<Driving> drives) =>
        from drive in drives.Rows where drive.Loop == Flowing.AtOncePlace && Beginning.IsAll(drive.Read) select new FlowFirst(drive.In, drive.Step, drive.Read);

    // How a fact is found.

    [Rule] static Facts<HasInexact> Inexact(Table<Declared> tables) => from table in tables.Rows from column in table.Columns.Rows where column.Type.IsInexact select new HasInexact(table);

    static Ref<Declared>? AboutRowsOf(Ref<FlowFactOf> fact) => Repeating.AboutRowsOf(fact.Fact.Fact);

    static bool IsSet(Ref<FlowFactOf> fact) => fact.Fact.Fact.Combine == Combining.Union;

    static bool HasHash(Ref<FlowFactOf> fact) => AboutRowsOf(fact) is null || IsSet(fact);

    static long WordsOf(Ref<Declared> fact) => fact.KeyWordsOf + fact.ValueWordsOf;

    // On CUDA a place in the table has 64 bits. Rules that ask whether a set has a member compare words.
    [Rule]
    static Facts<IsFoundByColumns> ByColumns(Table<FlowFactOf> facts) =>
        from fact in facts.Rows
        where !fact.Fact.Fact.HasInexact
            && (!IsCuda(fact.In) || (HasHash(fact) && fact.Fact.Fact.Combine != Combining.Only && !Flowing.Improves(fact.Fact.Fact) && WordsOf(fact.Fact.Fact) <= 2 && !fact.Fact.In.AsksForMembers))
        select new IsFoundByColumns(fact);

    // Its record.

    static Handed One(Ref<FlowFactOf> fact, int field) => field switch
    {
        0 => Hand.Said(Giving.Record),
        Columns or Held or Indexes or Firsts => Hand.List(),
        Rows => Hand.NewCount(),
        Candidates => Hand.Count(new Label(Parameter.ConcatTotal, Repeating.CandidatesAt(fact.Fact.Number), 0)),
        Ready => IsCuda(fact.In) ? Hand.NewColumn(Stored.Narrow) : Hand.Column(Labels.RowNumber()),
        Slots => IsCuda(fact.In) && HasHash(fact) ? Hand.NewColumn(Stored.Narrow) : Hand.Column(Labels.RowNumber()),
        IsKeyed => Hand.Flag(fact.IsFoundByColumns),
        Places => AboutRowsOf(fact) is { } table ? Hand.Count(new Label(Parameter.TableRows, table.Number, 0)) : Hand.Column(Labels.RowNumber()),
        Sizes => AboutRowsOf(fact) is not null && IsSet(fact) ? Hand.NewColumn(Stored.Narrow) : Hand.Column(Labels.RowNumber()),
        Pending or List => IsCuda(fact.In) && Flowing.Improves(fact.Fact.Fact) && fact.FlowUsesOf > 0 ? Hand.NewColumn(Stored.Narrow) : Hand.Column(Labels.RowNumber()),
        Problem => Hand.Said(fact.Fact.Fact.Combine == Combining.Only ? Giving.TwoValues : Giving.Null),
        _ => Hand.Said(fact.Fact.Fact.Nesting > 0 ? Giving.TooDeep : Giving.Null),
    };

    [Rule]
    static Facts<Argument> Records(Table<FlowFactOf> facts) =>
        from fact in facts.Rows
        from slot in fact.In.Slots.Part(0, 16).Rows
        select new Argument(fact.In, At(fact.Step), Of(fact.In, Facts), fact.Item, slot.Number, 0, One(fact, slot.Number), fact.Fact.Fact);

    [Rule]
    static Facts<Argument> OwnColumns(Table<FlowFactOf> facts, Table<TableColumn> columns) =>
        from fact in facts.Rows
        join column in columns.Rows on fact.Fact.Fact equals column.Table
        select new Argument(fact.In, At(fact.Step), Of(fact.In, Facts), fact.Item, Columns, Labels.PartOf(column.Column, column.Leaf), Hand.NewColumn(column.As), null);

    [Rule]
    static Facts<Argument> OtherColumns(Table<FlowFactOf> facts) =>
        from fact in facts.Rows
        from slot in fact.In.Slots.Part(0, 3).Rows
        where slot.Number == 0 ? fact.Fact.Fact.Nesting > 0 : slot.Number == 1 ? AboutRowsOf(fact) is not null && IsSet(fact) : AboutRowsOf(fact) is not null
        select new Argument(
            fact.In, At(fact.Step), Of(fact.In, Facts), fact.Item, slot.Number == 2 ? Firsts : Columns, slot.Number switch { 0 => DepthAt, 1 => NextAt, _ => 1 }, Hand.NewColumn(Stored.Narrow), null);

    internal static int WordPlace(int column, int leaf, int number) => WordsAt + column * 64 + 2 * leaf + number + 1;

    static int WordAt(Ref<TableColumn> column, int number) => WordPlace(column.Column, column.Leaf, number);

    static Label InRecord(Ref<FlowFactOf> fact, int field, int place) => new(Of(fact.In, Facts), Repeating.Loop(fact.Step), Labels.InRecord(fact.Item, field, place));

    /// <summary>Whether a word of a fact is compared once its hash is found. That of a row whose place is known is not, and neither is one of a value that can improve.</summary>
    static bool IsHeld(Ref<FlowFactOf> fact, Ref<TableColumn> column) =>
        IsCuda(fact.In) && !fact.IsFoundByColumns && (column.Column < fact.Fact.Fact.Keys ? HasHash(fact) : !Flowing.Improves(fact.Fact.Fact));

    [Rule]
    static Facts<Argument> WordColumns(Table<FlowFactOf> facts, Table<TableColumn> columns) =>
        from fact in facts.Rows
        join column in columns.Rows on fact.Fact.Fact equals column.Table
        where IsHeld(fact, column)
        from slot in fact.In.Slots.Part(0, Repeating.WordsIn(column)).Rows
        select new Argument(fact.In, At(fact.Step), Of(fact.In, Facts), fact.Item, Columns, WordAt(column, slot.Number), Hand.NewColumn(Stored.Narrow), null);

    /// <summary>Whether a column tells facts apart.</summary>
    static bool IsIdentity(Ref<FlowFactOf> fact, Ref<TableColumn> column) => IsSet(fact) || column.Column < fact.Fact.Fact.Keys;

    [Rule]
    static Facts<Argument> HeldWords(Table<FlowFactOf> facts, Table<TableColumn> columns) =>
        from fact in facts.Rows
        join column in columns.Rows on fact.Fact.Fact equals column.Table
        where IsHeld(fact, column) && IsIdentity(fact, column)
        from slot in fact.In.Slots.Part(0, Repeating.WordsIn(column)).Rows
        select new Argument(fact.In, At(fact.Step), Of(fact.In, Facts), fact.Item, Held, WordAt(column, slot.Number), Hand.Column(InRecord(fact, Columns, WordAt(column, slot.Number))), null);

    [Rule]
    static Facts<Argument> HeldColumns(Table<FlowFactOf> facts, Table<TableColumn> columns) =>
        from fact in facts.Rows
        where fact.IsFoundByColumns
        join column in columns.Rows on fact.Fact.Fact equals column.Table
        let part = Labels.PartOf(column.Column, column.Leaf)
        select new Argument(fact.In, At(fact.Step), Of(fact.In, Facts), fact.Item, Held, part, Hand.Column(InRecord(fact, Columns, part)), null);

    // What finds rows by what they refer to, or by the keys of a join. They are named as in rounds, where a command makes them.

    [Rule]
    static Facts<FlowIndexed> ByReferences(Table<FlowFactOf> facts, Table<ReferenceList> lists) =>
        from fact in facts.Rows
        join one in lists on fact.Fact.In equals one.Reference.Owner.In
        where one.Leaf.StillGrows && one.Leaf.GrownOf == fact.Fact
        select new FlowIndexed(fact, Times.BeforeNodes(8, one.Reference.Number, 0), 1);

    [Rule]
    static Facts<FlowIndexed> ByKeys(Table<FlowFactOf> facts, Table<Seek> sides) =>
        from fact in facts.Rows
        join side in sides.Rows on fact.Fact.In equals side.User.Owner.In
        where side.IsLookedFor && side.Relation.StillGrows
        from first in side.Relation.RouteFrom
        where first.GrownOf == fact.Fact
        select new FlowIndexed(fact, Times.Of(side.User.Number, 2 * side.Number), (int)side.WordsOfSide);

    [Rule]
    static Facts<IndexNumber> Number(Table<FlowIndexed> indexes, Table<FlowIndexed> others) =>
        from one in indexes.Rows join other in others.Rows on one.Of equals other.Of where other.Place <= one.Place select new IndexNumber(one, 1);

    [Rule]
    static Facts<Argument> IndexColumns(Table<FlowIndexed> indexes) =>
        from one in indexes.Rows
        from slot in one.Of.In.Slots.Part(1, one.Words + 1).Rows
        select new Argument(
            one.Of.In, At(one.Of.Step), Of(one.Of.In, Facts), one.Of.Item, Columns, IndexesAt + (int)one.IndexNumber * 64 + slot.Number,
            Hand.Column(slot.Number <= one.Words ? new Label(Parameter.ChainWords, one.Place, slot.Number) : new Label(Parameter.ChainNext, one.Place, 0)), null);

    [Rule]
    static Facts<Argument> IndexHeads(Table<FlowIndexed> indexes) =>
        from one in indexes.Rows
        select new Argument(
            one.Of.In, At(one.Of.Step), Of(one.Of.In, Facts), one.Of.Item, Indexes, (int)one.IndexNumber, Hand.Column(new Label(Parameter.ChainHeads, one.Place, 0)), null);

    // Everyone else names its columns as those of a table that merges make.

    [Rule]
    static Facts<AlsoCalled> KnownRows(Table<FlowFactOf> facts) =>
        from fact in facts.Rows select new AlsoCalled(fact.In, Repeating.Made(fact.Fact, Parameter.MergeKnownRows, 0), InRecord(fact, Rows, 0));

    [Rule]
    static Facts<AlsoCalled> KnownColumns(Table<FlowFactOf> facts, Table<TableColumn> columns) =>
        from fact in facts.Rows
        join column in columns.Rows on fact.Fact.Fact equals column.Table
        let part = Labels.PartOf(column.Column, column.Leaf)
        select new AlsoCalled(fact.In, Repeating.Made(fact.Fact, Parameter.MergeKnown, part), InRecord(fact, Columns, part));

    [Rule]
    static Facts<AlsoCalled> KnownDepths(Table<FlowFactOf> facts) =>
        from fact in facts.Rows
        where fact.Fact.Fact.Nesting > 0
        select new AlsoCalled(fact.In, Repeating.Made(fact.Fact, Parameter.MergeKnown, Unfolding.DepthPart), InRecord(fact, Columns, DepthAt));

    [Rule]
    static Facts<AlsoCalled> KnownPlaces(Table<FlowFactOf> facts) =>
        from fact in facts.Rows
        where AboutRowsOf(fact) is not null && !IsSet(fact)
        select new AlsoCalled(fact.In, Repeating.Made(fact.Fact, Parameter.MergeIndex, 0), InRecord(fact, Firsts, 1));

    // What there is to begin with: the candidates of each fact, and then the rows of rules that read none.

    const int FirstsAfter = 1 << 12;

    [Rule]
    static Facts<Argument> GivenFacts(Table<FlowFactOf> facts) =>
        from fact in facts.Rows
        select new Argument(
            fact.In, At(fact.Step), Of(fact.In, Given), 0, 0, fact.Item + 1, Hand.Count(new Label(Parameter.ConcatTotal, Repeating.CandidatesAt(fact.Fact.Number), 0)), null);

    [Rule]
    static Facts<Argument> GivenFirst(Table<FlowFirst> all) =>
        from one in all select new Argument(one.In, At(one.Step), Of(one.In, Given), 0, 0, FirstsAfter + one.Read.Number, Hand.Count(Labels.RowsOf(one.Read)), null);

    // Parts of rules.

    [Rule]
    static Facts<TurnOfPart> Numbers(Table<FlowStretch> all, Table<FlowStretch> others) =>
        from one in all.Rows join other in others.Rows on one.Of equals other.Of where other.End.Number <= one.End.Number select new TurnOfPart(one, 1);

    [Rule]
    static Facts<FlowRound> Rounds(Table<FlowRepeat> repeats, Table<FlowStretch> parts) =>
        from repeat in repeats.Rows
        join part in parts.Rows on new { repeat.In, repeat.Step } equals new { part.Of.In, part.Of.Step }
        select new FlowRound(repeat, (int)part.TurnOfPart);

    // What was found before is put in by a part of its own.
    [Rule] static Facts<FlowRound> FirstRound(Table<FlowRepeat> repeats) => from repeat in repeats.Rows select new FlowRound(repeat, 1);

    [Rule] static Facts<GivesFacts> ByCandidates(Table<FlowRound> rounds) => from round in rounds.Rows where round.Number == 1 select new GivesFacts(round);

    [Rule]
    static Facts<GivesFacts> ByLast(Table<FlowRound> rounds, Table<FlowStretch> parts) =>
        from round in rounds.Rows
        join part in parts.Rows on new { round.Of.In, round.Of.Step } equals new { part.Of.In, part.Of.Step }
        where part.TurnOfPart == round.Number && part.End.Kind == NodeKind.Rule
        select new GivesFacts(round);

    [Rule]
    static Facts<GivesRows> ByOthers(Table<FlowRound> rounds, Table<FlowStretch> parts) =>
        from round in rounds.Rows
        join part in parts.Rows on new { round.Of.In, round.Of.Step } equals new { part.Of.In, part.Of.Step }
        where part.TurnOfPart == round.Number && part.End.Kind != NodeKind.Rule
        select new GivesRows(round);

    [Rule]
    static Facts<GivesLists> ByWalks(Table<FlowRound> rounds, Table<FlowStretch> parts) =>
        from round in rounds.Rows
        join part in parts.Rows on new { round.Of.In, round.Of.Step } equals new { part.Of.In, part.Of.Step }
        where part.TurnOfPart == round.Number && part.End.Kind != NodeKind.Rule && Repeating.Walks(part.End, part.Of)
        select new GivesLists(round);

    [Rule] static Facts<MostParts> Most(Table<FlowRound> rounds) => from round in rounds select new MostParts(round.Of, round.Number);

    // For WebGPU: how many rules each row is for, what each round of parts does, and how long a record is.

    const int UsesOfEach = 4, Parts = 5, RecordWords = 6;

    [Rule]
    static Facts<Argument> UsesGiven(Table<FlowFactOf> facts) =>
        from fact in facts.Rows
        where !IsCuda(fact.In)
        from slot in fact.In.Slots.Part(0, 2).Rows
        select new Argument(
            fact.In, At(fact.Step), Parameter.AdvanceKernel + UsesOfEach, 0, 0, fact.Item + 1 + slot.Number * 1024, Hand.Number(slot.Number > 0 ? 1 : (int)fact.FlowUsesOf), null);

    [Rule]
    static Facts<Argument> UsesOfFirst(Table<FlowFirst> all) =>
        from one in all where !IsCuda(one.In) select new Argument(one.In, At(one.Step), Parameter.AdvanceKernel + UsesOfEach, 0, 0, FirstsAfter + one.Read.Number, Hand.Number(1), null);

    [Rule]
    static Facts<Argument> RoundsGiven(Table<FlowRound> rounds) =>
        from round in rounds.Rows
        where !IsCuda(round.Of.In)
        from slot in round.Of.In.Slots.Part(0, 4).Rows
        select new Argument(
            round.Of.In, At(round.Of.Step), Parameter.AdvanceKernel + Parts, round.Number - 1, slot.Number, 0,
            slot.Number switch { 0 => Hand.Said(Giving.Record), 1 => Hand.Flag(round.GivesFacts), 2 => Hand.Flag(round.GivesRows), _ => Hand.Flag(round.GivesLists) }, null);

    static int WordsHeld(Ref<FlowFactOf> fact, Ref<TableColumn> column) => Repeating.WordsIn(column) * (fact.IsFoundByColumns ? 1 : 2);

    [Rule]
    static Facts<WordsOfRecord> CountRecord(Table<FlowFactOf> facts, Table<TableColumn> columns) =>
        from fact in facts.Rows join column in columns.Rows on fact.Fact.Fact equals column.Table select new WordsOfRecord(fact, WordsHeld(fact, column));

    [Rule] static Facts<WordsOfRecord> CountDepth(Table<FlowFactOf> facts) => from fact in facts.Rows select new WordsOfRecord(fact, fact.Fact.Fact.Nesting > 0 ? 2 : 1);

    [Rule]
    static Facts<MostWords> Longest(Table<FlowRepeat> repeats, Table<FlowFactOf> facts) =>
        from repeat in repeats.Rows
        join fact in facts.Rows on new { repeat.In, repeat.Step } equals new { fact.In, fact.Step }
        select new MostWords(repeat, fact.WordsOfRecord);

    // For CUDA: a source of rows for each fact, its candidates and each rule that reads none, and the uses of each.

    [Rule]
    static Facts<FlowRoom> OfFacts(Table<FlowRepeat> repeats, Table<FlowFactOf> facts) =>
        from repeat in repeats.Rows join fact in facts.Rows on new { repeat.In, repeat.Step } equals new { fact.In, fact.Step } select new FlowRoom(repeat, 3 + fact.FlowUsesOf);

    [Rule]
    static Facts<FlowRoom> OfFirst(Table<FlowRepeat> repeats, Table<FlowFirst> all) =>
        from repeat in repeats.Rows join one in all on new { repeat.In, repeat.Step } equals new { one.In, one.Step } select new FlowRoom(repeat, 2);

    // What kernels are written with.

    [Rule]
    static Facts<WordsOfAll> CountAll(Table<FlowFactOf> facts, Table<TableColumn> columns) =>
        from fact in facts.Rows join column in columns.Rows on fact.Fact.Fact equals column.Table select new WordsOfAll(fact, Repeating.WordsIn(column));

    [Rule]
    static Facts<WordsOfIdentity> CountIdentity(Table<FlowFactOf> facts, Table<TableColumn> columns) =>
        from fact in facts.Rows
        join column in columns.Rows on fact.Fact.Fact equals column.Table
        where IsIdentity(fact, column)
        select new WordsOfIdentity(fact, Repeating.WordsIn(column));

    [Rule]
    static Facts<ColumnsOfIdentity> CountColumns(Table<FlowFactOf> facts, Table<TableColumn> columns) =>
        from fact in facts.Rows
        join column in columns.Rows on fact.Fact.Fact equals column.Table
        where IsIdentity(fact, column)
        select new ColumnsOfIdentity(fact, 1);

    // Rules that count, the uses of rows, and their parts.

    [Rule]
    static Facts<FlowCounting> Counting(Table<Driving> drives, Table<FlowStretch> parts) =>
        from part in parts.Rows
        join drive in drives.Rows on part.Of equals drive
        from output in drive.Read.Owner.Root.Second
        from fact in output.GrownOf
        where !fact.IsHelper
        select new FlowCounting(drive.In, drive.Step, drive.Read.Owner.Root);

    [Rule]
    static Facts<FlowCounted> CountedBefore(Table<FlowCounting> rules, Table<FlowCounting> others) =>
        from one in rules.Rows
        join other in others.Rows on new { one.In, one.Step } equals new { other.In, other.Step }
        where other.Rule.Number <= one.Rule.Number
        select new FlowCounted(one.In, one.Step, one.Rule, 1);

    static bool IsBefore(Ref<Driving> other, Ref<Driving> one) =>
        other.Read.Number < one.Read.Number || (other.Read.Number == one.Read.Number && other.Drive <= one.Drive);

    [Rule]
    static Facts<FlowUseNumber> Ways(Table<Driving> drives, Table<Driving> others) =>
        from one in drives.Rows
        where one.Loop == Flowing.AtOncePlace
        join other in others.Rows on new { one.In, one.Step, one.Loop } equals new { other.In, other.Step, other.Loop }
        where Beginning.IsAll(one.Read) ? Beginning.IsAll(other.Read) && IsBefore(other, one) : !Beginning.IsAll(other.Read) && other.Read.GrownOf == one.Read.GrownOf && IsBefore(other, one)
        select new FlowUseNumber(one, 1);

    [Rule]
    static Facts<FlowStageOf> OfFactRows(Table<FlowStretch> parts, Table<FlowFactOf> facts) =>
        from part in parts.Rows
        where !Beginning.IsAll(part.Of.Read)
        join fact in facts.Rows on new { part.Of.In, part.Of.Step } equals new { fact.In, fact.Step }
        where part.Of.Read.GrownOf == fact.Fact
        select new FlowStageOf(part.Of.In, part.Of.Step, fact.Item, (int)part.Of.FlowUseNumber - 1, (int)part.TurnOfPart - 1, part.Of.Read, FlowParting.BodyOf(part));

    [Rule]
    static Facts<FlowStageOf> OfFirstRows(Table<FlowStretch> parts) =>
        from part in parts.Rows
        where Beginning.IsAll(part.Of.Read)
        select new FlowStageOf(part.Of.In, part.Of.Step, -1, (int)part.Of.FlowUseNumber - 1, (int)part.TurnOfPart - 1, part.Of.Read, FlowParting.BodyOf(part));

    // The words that are compared, by their numbers among all words of a fact.

    static bool IsNotAfter(Ref<TableColumn> other, Ref<TableColumn> column) => other.Column < column.Column || (other.Column == column.Column && other.Leaf <= column.Leaf);

    [Rule]
    static Facts<FlowWordsUpTo> Words(Table<FlowFactOf> facts, Table<TableColumn> columns, Table<TableColumn> others) =>
        from fact in facts.Rows
        join column in columns.Rows on fact.Fact.Fact equals column.Table
        join other in others.Rows on column.Table equals other.Table
        where IsNotAfter(other, column)
        select new FlowWordsUpTo(fact, column, Repeating.WordsIn(other));

    [Rule]
    static Facts<FlowHeldWord> ComparedWords(Table<FlowWordsUpTo> upTo) =>
        from one in upTo
        where IsHeld(one.Of, one.Column)
        from slot in one.Of.In.Slots.Part(0, Repeating.WordsIn(one.Column)).Rows
        select new FlowHeldWord(
            one.Of.In, one.Of.Step, one.Of.Item, (int)one.Number - Repeating.WordsIn(one.Column) + slot.Number, WordAt(one.Column, slot.Number));

    static int ComparedColumns(Ref<FlowFactOf> fact) => fact.IsFoundByColumns ? 0 : IsBetter(fact) ? fact.Fact.Fact.Keys : fact.Fact.Fact.Columns.Count;

    static FlowForm FormOf(Ref<FlowFactOf> fact) => fact.IsFoundByColumns ? FlowForm.Keyed : IsCuda(fact.In) && HasHash(fact) ? FlowForm.Hashed : FlowForm.Placed;

    static bool IsBetter(Ref<FlowFactOf> fact) => IsCuda(fact.In) && Flowing.Improves(fact.Fact.Fact);

    /// <summary>A value that improves is a number, and a reference is one of 32 bits with a sign.</summary>
    static Primitive BestOf(Ref<FlowFactOf> fact) =>
        fact.Fact.Fact.Columns.At(fact.Fact.Fact.Keys) is { } value && value.Type.Form is TypeForm.Primitive or TypeForm.Named ? value.Type.Primitive : Primitive.I32;

    // Where rows are found by their columns there are no words, and of a value that improves only those that tell the fact apart are kept.
    [Rule]
    static Facts<FlowShape> Shapes(Table<FlowFactOf> facts) =>
        from fact in facts.Rows
        select new FlowShape(
            fact.In, fact.Step, fact.Item, IsBetter(fact), fact.Fact.Fact.Combine == Combining.Min, IsBetter(fact) ? BestOf(fact) : default,
            fact.IsFoundByColumns ? 0 : IsBetter(fact) ? fact.WordsOfIdentity : fact.WordsOfAll, FormOf(fact), fact.WordsOfIdentity, fact.ColumnsOfIdentity,
            IsSet(fact), fact.WordsOfAll, ComparedColumns(fact));

    // A block has 512 tasks and one more for each use and source, and room beyond them for twice the parts of the longest rule.

    static int Usual(Ref<FlowRepeat> repeat) => 512 + (int)repeat.FlowRoom;

    static int Room(Ref<FlowRepeat> repeat) => Usual(repeat) + 2 * (repeat.MostParts ?? 0);

    // A task has four words, and the rows that were met before the last two parts.
    static int TaskWords(Ref<FlowRepeat> repeat) => 4 + Math.Max((repeat.MostParts ?? 0) - 2, 0);

    [Rule]
    static Facts<FlowTasks> Tasks(Table<FlowRepeat> repeats) =>
        from repeat in repeats.Rows where IsCuda(repeat.In) select new FlowTasks(repeat.In, repeat.Step, Usual(repeat), Room(repeat), TaskWords(repeat));

    static Handed OfRepeat(Ref<FlowRepeat> repeat, int number) => number switch
    {
        0 => Hand.Kernel(KernelForm.AtOnce, new Label(Of(repeat.In, 0), Repeating.Loop(repeat.Step), 0)),
        1 => Hand.ColumnsRead(),
        2 => Hand.CountsRead(),
        4 => IsCuda(repeat.In) ? Hand.NewColumn(Stored.Narrow) : Hand.Nothing(),
        5 => IsCuda(repeat.In) ? Hand.Number(Room(repeat)) : Hand.Nothing(),
        6 => Hand.Number(IsCuda(repeat.In) ? TaskWords(repeat) : (int)(repeat.MostWords ?? 0)),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<Argument> Others(Table<FlowRepeat> repeats) =>
        from repeat in repeats.Rows
        from slot in repeat.In.Slots.Part(0, 7).Rows
        let value = OfRepeat(repeat, slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(repeat.In, At(repeat.Step), Of(repeat.In, slot.Number), 0, 0, 0, value, null);

    // How many rows each rule has made, but for those that nobody wrote and those that have run before.
    [Rule]
    static Facts<Argument> Counted(Table<Driving> drives) =>
        from drive in drives.Rows
        where drive.Loop == Flowing.AtOncePlace
        from output in drive.Read.Owner.Root.Second
        from fact in output.GrownOf
        where !fact.IsHelper
        select new Argument(
            drive.In, At(drive.Step), Of(drive.In, Made), 0, 0, drive.Read.Owner.Root.Number + 1, Hand.Count(new Label(Parameter.RuleRows, drive.Read.Owner.Root.Number, 0)), null);
}

/// <summary>What finds rows of such a fact by some words. Its columns are named like those of a chain with this place.</summary>
[Fact(Combine.Any)] public readonly partial record struct FlowIndexed(Ref<FlowFactOf> Of, int Place, int Words);

/// <summary>Which of those of its fact it is, from 1 on.</summary>
[Fact(Combine.Sum)] public readonly partial record struct IndexNumber(Ref<FlowIndexed> Index, long Number);

[Repeat(BoundedBy = "how deep types are nested")]
static class Comparing
{
    [Rule]
    static Facts<IsInexact> Itself(Table<Typed> types) =>
        from type in types.Rows
        where type.Form == TypeForm.Optional ? !(type.Of is { } inside && inside.Form == TypeForm.Ref) : type.Form is TypeForm.Primitive or TypeForm.Named && type.Fields.Count == 0 && type.Primitive is Primitive.F32 or Primitive.F64
        select new IsInexact(type);

    [Rule] static Facts<IsInexact> OfFields(Table<Typed> types) => from type in types.Rows from field in type.Fields.Rows where field.Type.IsInexact select new IsInexact(type);
}
