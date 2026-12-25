using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// How the kernels of a repeat that has no rounds lay out what they have at hand of a fact, in the registers of a card or in the words of a
// record, and which numbers the parts of rules have in them.

/// <summary>A column that a record of a fact has: those of the fact, and then how deep its row is nested.</summary>
[Fact(Combine.Any)] public readonly partial record struct FlowKnown(Ref<FlowFactOf> Of, int Place, bool IsWide);

/// <summary>How many columns of a fact up to one, and with it, have 32 bits, and how many 64.</summary>
[Fact(Combine.Sum)] public readonly partial record struct NarrowUpTo(Ref<FlowKnown> At, long Number);

[Fact(Combine.Sum)] public readonly partial record struct WideUpTo(Ref<FlowKnown> At, long Number);

/// <summary>The same for all of them.</summary>
[Fact(Combine.Sum)] public readonly partial record struct NarrowKnown(Ref<FlowFactOf> Of, long Number);

[Fact(Combine.Sum)] public readonly partial record struct WideKnown(Ref<FlowFactOf> Of, long Number);

/// <summary>How many words a record has places for that say which fact it is.</summary>
[Fact(Combine.Any)] public readonly partial record struct HeldPlaces(Ref<FlowFactOf> Of, long Number);

/// <summary>How many registers of 32 bits and of 64 a thread has, which is room for any one fact.</summary>
[Fact(Combine.Max)] public readonly partial record struct NarrowRegisters(Ref<FlowRepeat> Of, long Number);

[Fact(Combine.Max)] public readonly partial record struct WideRegisters(Ref<FlowRepeat> Of, long Number);

/// <summary>Where a record has a column: in which register of a card, or at which word.</summary>
/// <param name="Number">Which of the columns of the record it is.</param>
[Fact(Combine.Any)] public readonly partial record struct FlowColumnAt(Ref<Partition> In, int Step, int Item, int Number, int At);

/// <summary>What the kernels do with a fact, and where its record has what.</summary>
/// <param name="HeldAt">The register or word of the first word that says which fact it is. The others follow.</param>
/// <param name="KnownWords">How many words the columns are.</param>
/// <param name="Hashed">How many of the first words the hash is of.</param>
/// <param name="First">For a heap: at which word of a record what tells facts apart begins, how many words that is, and how many follow it that must be the same then.</param>
/// <param name="IsPaired">Whether its two columns are compared as one number of 64 bits.</param>
/// <param name="IsListed">Whether the rows are listed by the row that they are about.</param>
/// <param name="IsTaken">Whether rows are taken from a list, because rules read a value that can improve.</param>
/// <param name="IsAwaited">Whether rows are taken as they are written, because rules read them.</param>
[Fact(Combine.Any)] public readonly partial record struct FlowRecord(
    Ref<Partition> In, int Step, int Item, int HeldAt, int KnownWords, int Hashed, int First, int Count, int Others, bool IsPaired, bool IsListed, bool IsTaken, bool IsAwaited, bool IsNested);

/// <summary>Of which of these three not all facts have the same: then the kernels have a list of them.</summary>
[Fact(Combine.Any)] public readonly partial record struct FlowDiffers(Ref<Partition> In, int Step, int Which);

/// <summary>How many facts a repeat has, how many uses of their rows, and how many ways there are to begin with rows that are known before.</summary>
[Fact(Combine.Sum)] public readonly partial record struct FactsAtOnce(Ref<FlowRepeat> Of, long Number);

[Fact(Combine.Sum)] public readonly partial record struct UsesOfFacts(Ref<FlowRepeat> Of, long Number);

[Fact(Combine.Sum)] public readonly partial record struct UsesOfRows(Ref<FlowRepeat> Of, long Number);

/// <summary>A part of a rule, with its repeat.</summary>
[Fact(Combine.Any)] public readonly partial record struct PartAtOnce(Ref<FlowRepeat> Of, int Item, int Use, int Turn);

/// <summary>How many uses there are up to that of a part, and how many parts that are not the first of their use up to this one, itself included.</summary>
[Fact(Combine.Sum)] public readonly partial record struct FirstPartsUpTo(Ref<PartAtOnce> Part, long Number);

[Fact(Combine.Sum)] public readonly partial record struct LaterPartsUpTo(Ref<PartAtOnce> Part, long Number);

[Fact(Combine.Any)] public readonly partial record struct PartIndex(Ref<PartAtOnce> Part, int Number);

[Fact(Combine.Any)] public readonly partial record struct HasNextPart(Ref<PartAtOnce> Part);

/// <summary>A part by its number in the kernels, with that of the next one of its use, or -1.</summary>
/// <param name="Item">The fact that its use is of, or -1 for rows that are known before.</param>
/// <param name="Use">Which of the uses of these, or -1 for the part that puts in the candidates of the fact.</param>
[Fact(Combine.Any)] public readonly partial record struct FlowPartAt(Ref<Partition> In, int Step, int Number, int Item, int Use, int Turn, int Next);

/// <summary>Every source of rows has some uses, one after another: which is the first. The facts are sources, then their candidates, and then the rows that are known before.</summary>
[Fact(Combine.Any)] public readonly partial record struct FlowSourceAt(Ref<Partition> In, int Step, int Number, int FirstUse);

[Fact(Combine.Sum)] public readonly partial record struct UsesBefore(Ref<FlowFactOf> Of, long Number);

/// <summary>All of a repeat.</summary>
/// <param name="Begun">How many uses are of rows that the kernel makes, and so has to wait for.</param>
/// <param name="Turns">How many parts the longest rule has, and <paramref name="Met"/> how many rows a thread keeps that it has met before the last two.</param>
[Fact(Combine.Any)] public readonly partial record struct FlowKernelOf(
    Ref<Partition> In, int Step, int Uses, int Begun, int Sources, int Narrow, int Wide, int Turns, int Met, bool IsImproving);

/// <summary>What the parts that have some turn do.</summary>
[Fact(Combine.Any)] public readonly partial record struct FlowTurn(Ref<Partition> In, int Step, int Turn, bool GoesOn, bool GivesFacts);

[Fact(Combine.Any)] public readonly partial record struct IsImproving(Ref<FlowRepeat> Of);

[Stage(
    Reads = [
        typeof(Partition), typeof(GrownFact), typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(TableColumn), typeof(Slot), typeof(FlowRepeat), typeof(FlowFactOf), typeof(FlowUsesOf), typeof(FlowShape),
        typeof(FlowStageOf), typeof(FlowRound), typeof(GivesFacts), typeof(MostParts)])]
public static class FlowLayout
{
    static bool IsForCuda(Ref<Partition> partition) => partition.Target == Target.Cuda;

    [Rule]
    static Facts<FlowKnown> Columns(Table<FlowFactOf> facts, Table<TableColumn> columns) =>
        from fact in facts.Rows
        join column in columns.Rows on fact.Fact.Fact equals column.Table
        select new FlowKnown(fact, Labels.PartOf(column.Column, column.Leaf), column.As == Stored.Wide);

    [Rule]
    static Facts<FlowKnown> DepthColumns(Table<FlowFactOf> facts) =>
        from fact in facts.Rows where fact.Fact.Fact.Nesting > 0 select new FlowKnown(fact, FlowTables.DepthAt, false);

    [Rule]
    static Facts<NarrowUpTo> Narrows(Table<FlowKnown> columns, Table<FlowKnown> others) =>
        from one in columns.Rows join other in others.Rows on one.Of equals other.Of where !other.IsWide && other.Place <= one.Place select new NarrowUpTo(one, 1);

    [Rule]
    static Facts<WideUpTo> Wides(Table<FlowKnown> columns, Table<FlowKnown> others) =>
        from one in columns.Rows join other in others.Rows on one.Of equals other.Of where other.IsWide && other.Place <= one.Place select new WideUpTo(one, 1);

    [Rule] static Facts<NarrowKnown> AllNarrow(Table<FlowKnown> columns) => from column in columns.Rows where !column.IsWide select new NarrowKnown(column.Of, 1);

    [Rule] static Facts<WideKnown> AllWide(Table<FlowKnown> columns) => from column in columns.Rows where column.IsWide select new WideKnown(column.Of, 1);

    [Rule]
    static Facts<HeldPlaces> Held(Table<FlowShape> shapes, Table<FlowFactOf> facts) =>
        from shape in shapes.Rows
        join fact in facts.Rows on new { shape.In, shape.Step, shape.Item } equals new { fact.In, fact.Step, fact.Item }
        select new HeldPlaces(fact, shape.Held);

    [Rule]
    static Facts<NarrowRegisters> Narrowest(Table<FlowRepeat> repeats, Table<HeldPlaces> facts) =>
        from repeat in repeats.Rows
        join fact in facts.Rows on new { repeat.In, repeat.Step } equals new { fact.Of.In, fact.Of.Step }
        select new NarrowRegisters(repeat, fact.Of.NarrowKnown + fact.Number);

    [Rule]
    static Facts<WideRegisters> Widest(Table<FlowRepeat> repeats, Table<FlowFactOf> facts) =>
        from repeat in repeats.Rows join fact in facts.Rows on new { repeat.In, repeat.Step } equals new { fact.In, fact.Step } select new WideRegisters(repeat, fact.WideKnown);

    static int WordsKnown(Ref<FlowFactOf> fact) => (int)(fact.NarrowKnown + 2 * fact.WideKnown);

    // A card has registers of 32 bits, and after those of all narrow columns and words the ones of 64. A record in the heap begins with a word of its own.

    static int RegisterOf(Ref<FlowKnown> column, long narrow) => column.IsWide ? (int)(narrow + column.WideUpTo - 1) : (int)column.NarrowUpTo - 1;

    static int WordOf(Ref<FlowKnown> column) => (int)(column.NarrowUpTo + 2 * column.WideUpTo) - (column.IsWide ? 2 : 1) + 1;

    [Rule]
    static Facts<FlowColumnAt> InRegisters(Table<FlowRepeat> repeats, Table<FlowKnown> columns) =>
        from repeat in repeats.Rows
        join column in columns.Rows on new { repeat.In, repeat.Step } equals new { column.Of.In, column.Of.Step }
        where IsForCuda(repeat.In)
        select new FlowColumnAt(repeat.In, repeat.Step, column.Of.Item, (int)(column.NarrowUpTo + column.WideUpTo) - 1, RegisterOf(column, repeat.NarrowRegisters ?? 0));

    [Rule]
    static Facts<FlowColumnAt> InWords(Table<FlowKnown> columns) =>
        from column in columns.Rows
        where !IsForCuda(column.Of.In)
        select new FlowColumnAt(column.Of.In, column.Of.Step, column.Of.Item, (int)(column.NarrowUpTo + column.WideUpTo) - 1, WordOf(column));

    static bool IsByColumns(FlowForm form) => form == FlowForm.Keyed;

    // In the heap, what is found by columns is compared in them, right after the word of the record's own. Otherwise in the words that follow them.

    static int FirstWord(Ref<FlowFactOf> fact, FlowForm form) => IsByColumns(form) ? 1 : 1 + WordsKnown(fact);

    // How deep a row is nested is after its columns, and says nothing about whether two are the same.
    static int Depths(Ref<FlowFactOf> fact) => fact.Fact.Fact.Nesting > 0 ? 1 : 0;

    static int OtherWords(Ref<FlowFactOf> fact, FlowForm form, long held, long words) =>
        IsByColumns(form) ? WordsKnown(fact) - Depths(fact) - (int)words : (int)(held - words);

    static bool IsTaken(Ref<FlowFactOf> fact, bool isBetter) => isBetter && fact.FlowUsesOf > 0;

    [Rule]
    static Facts<FlowRecord> Records(Table<FlowShape> shapes, Table<FlowFactOf> facts) =>
        from shape in shapes.Rows
        join fact in facts.Rows on new { shape.In, shape.Step, shape.Item } equals new { fact.In, fact.Step, fact.Item }
        select new FlowRecord(
            shape.In, shape.Step, shape.Item, IsForCuda(shape.In) ? (int)fact.NarrowKnown : 1 + WordsKnown(fact), WordsKnown(fact), shape.Form == FlowForm.Hashed ? (int)shape.Words : 0,
            FirstWord(fact, shape.Form), (int)shape.Words, OtherWords(fact, shape.Form, shape.Held, shape.Words),
            IsByColumns(shape.Form) && fact.NarrowKnown + fact.WideKnown - Depths(fact) > 1, shape.IsSet && Repeating.AboutRowsOf(fact.Fact.Fact) is not null, IsTaken(fact, shape.IsBetter),
            fact.FlowUsesOf > 0 && !IsTaken(fact, shape.IsBetter), fact.Fact.Fact.Nesting > 0);

    static int Part(Ref<FlowRecord> record, int which) => which == 0 ? record.First : which == 1 ? record.Count : record.Others;

    [Rule]
    static Facts<FlowDiffers> Differ(Table<FlowRecord> records, Table<FlowRecord> others, Table<FlowRepeat> repeats) =>
        from repeat in repeats.Rows
        join one in records.Rows on new { repeat.In, repeat.Step } equals new { one.In, one.Step }
        join other in others.Rows on new { one.In, one.Step } equals new { other.In, other.Step }
        from slot in repeat.In.Slots.Part(0, 3).Rows
        where Part(one, slot.Number) != Part(other, slot.Number)
        select new FlowDiffers(repeat.In, repeat.Step, slot.Number);

    // The uses, their parts, and the numbers of these: the first parts of all uses, and then the others.

    [Rule]
    static Facts<PartAtOnce> Parts(Table<FlowRepeat> repeats, Table<FlowStageOf> parts) =>
        from repeat in repeats.Rows
        join part in parts.Rows on new { repeat.In, repeat.Step } equals new { part.In, part.Step }
        select new PartAtOnce(repeat, part.Item, part.Use, part.Turn);

    [Rule]
    static Facts<FactsAtOnce> CountFacts(Table<FlowRepeat> repeats, Table<FlowFactOf> facts) =>
        from repeat in repeats.Rows join fact in facts.Rows on new { repeat.In, repeat.Step } equals new { fact.In, fact.Step } select new FactsAtOnce(repeat, 1);

    [Rule] static Facts<UsesOfFacts> CountUses(Table<PartAtOnce> parts) => from part in parts.Rows where part.Turn == 0 && part.Item >= 0 select new UsesOfFacts(part.Of, 1);

    [Rule] static Facts<UsesOfRows> CountRows(Table<PartAtOnce> parts) => from part in parts.Rows where part.Turn == 0 && part.Item < 0 select new UsesOfRows(part.Of, 1);

    // Uses of facts come in the order of these, and then those of rows that are known before.

    static int Rank(int item) => item < 0 ? 1 << 20 : item;

    static bool IsUpTo(Ref<PartAtOnce> other, Ref<PartAtOnce> one) =>
        Rank(other.Item) < Rank(one.Item) || (other.Item == one.Item && (other.Use < one.Use || (other.Use == one.Use && other.Turn <= one.Turn)));

    [Rule]
    static Facts<FirstPartsUpTo> Firsts(Table<PartAtOnce> parts, Table<PartAtOnce> others) =>
        from one in parts.Rows join other in others.Rows on one.Of equals other.Of where other.Turn == 0 && IsUpTo(other, one) select new FirstPartsUpTo(one, 1);

    [Rule]
    static Facts<LaterPartsUpTo> Later(Table<PartAtOnce> parts, Table<PartAtOnce> others) =>
        from one in parts.Rows join other in others.Rows on one.Of equals other.Of where other.Turn > 0 && IsUpTo(other, one) select new LaterPartsUpTo(one, 1);

    // The candidates of each fact are a use of their own, between the two.
    static int Total(Ref<FlowRepeat> repeat) => (int)(repeat.UsesOfFacts + repeat.FactsAtOnce + repeat.UsesOfRows);

    static int PlaceAmongParts(Ref<PartAtOnce> part) =>
        part.Turn > 0 ? Total(part.Of) + (int)part.LaterPartsUpTo - 1 : (int)(part.FirstPartsUpTo - 1 + (part.Item < 0 ? part.Of.FactsAtOnce : 0));

    [Rule] static Facts<PartIndex> Numbered(Table<PartAtOnce> parts) => from part in parts.Rows select new PartIndex(part, PlaceAmongParts(part));

    [Rule]
    static Facts<HasNextPart> Followed(Table<PartAtOnce> parts, Table<PartAtOnce> others) =>
        from one in parts.Rows
        join other in others.Rows on new { one.Of, one.Item, one.Use } equals new { other.Of, other.Item, other.Use }
        where other.Turn == one.Turn + 1
        select new HasNextPart(one);

    [Rule]
    static Facts<FlowPartAt> WithNext(Table<PartIndex> parts, Table<PartIndex> others) =>
        from one in parts.Rows
        join other in others.Rows on new { one.Part.Of, one.Part.Item, one.Part.Use } equals new { other.Part.Of, other.Part.Item, other.Part.Use }
        where other.Part.Turn == one.Part.Turn + 1
        select new FlowPartAt(one.Part.Of.In, one.Part.Of.Step, one.Number, one.Part.Item, one.Part.Use, one.Part.Turn, other.Number);

    [Rule]
    static Facts<FlowPartAt> Last(Table<PartIndex> parts) =>
        from one in parts.Rows
        where !one.Part.HasNextPart
        select new FlowPartAt(one.Part.Of.In, one.Part.Of.Step, one.Number, one.Part.Item, one.Part.Use, one.Part.Turn, -1);

    [Rule]
    static Facts<FlowPartAt> Candidates(Table<FlowRepeat> repeats, Table<FlowFactOf> facts) =>
        from repeat in repeats.Rows
        join fact in facts.Rows on new { repeat.In, repeat.Step } equals new { fact.In, fact.Step }
        select new FlowPartAt(repeat.In, repeat.Step, (int)repeat.UsesOfFacts + fact.Item, fact.Item, -1, 0, -1);

    [Rule]
    static Facts<UsesBefore> Earlier(Table<FlowFactOf> facts, Table<FlowFactOf> others) =>
        from one in facts.Rows
        join other in others.Rows on new { one.In, one.Step } equals new { other.In, other.Step }
        where other.Item < one.Item
        select new UsesBefore(one, other.FlowUsesOf);

    [Rule]
    static Facts<FlowSourceAt> OfFacts(Table<FlowRepeat> repeats, Table<FlowFactOf> facts) =>
        from repeat in repeats.Rows
        join fact in facts.Rows on new { repeat.In, repeat.Step } equals new { fact.In, fact.Step }
        select new FlowSourceAt(repeat.In, repeat.Step, fact.Item, (int)fact.UsesBefore);

    [Rule]
    static Facts<FlowSourceAt> OfCandidates(Table<FlowRepeat> repeats, Table<FlowFactOf> facts) =>
        from repeat in repeats.Rows
        join fact in facts.Rows on new { repeat.In, repeat.Step } equals new { fact.In, fact.Step }
        select new FlowSourceAt(repeat.In, repeat.Step, (int)repeat.FactsAtOnce + fact.Item, (int)repeat.UsesOfFacts + fact.Item);

    [Rule]
    static Facts<FlowSourceAt> OfRows(Table<PartAtOnce> parts) =>
        from part in parts.Rows
        where part.Item < 0 && part.Turn == 0
        select new FlowSourceAt(part.Of.In, part.Of.Step, 2 * (int)part.Of.FactsAtOnce + part.Use, (int)(part.Of.UsesOfFacts + part.Of.FactsAtOnce) + part.Use);

    [Rule]
    static Facts<IsImproving> Improving(Table<FlowRepeat> repeats, Table<FlowRecord> records) =>
        from repeat in repeats.Rows
        join record in records.Rows on new { repeat.In, repeat.Step } equals new { record.In, record.Step }
        where record.IsTaken
        select new IsImproving(repeat);

    [Rule]
    static Facts<FlowKernelOf> Kernels(Table<FlowRepeat> repeats) =>
        from repeat in repeats.Rows
        let turns = repeat.MostParts ?? 0
        select new FlowKernelOf(
            repeat.In, repeat.Step, Total(repeat), (int)repeat.UsesOfFacts, (int)(2 * repeat.FactsAtOnce + repeat.UsesOfRows), (int)(repeat.NarrowRegisters ?? 0), (int)(repeat.WideRegisters ?? 0),
            turns, Math.Max(turns - 2, 0), repeat.IsImproving);

    [Rule]
    static Facts<FlowTurn> Turns(Table<FlowRound> rounds) => from round in rounds.Rows select new FlowTurn(round.Of.In, round.Of.Step, round.Number - 1, round.Number < (round.Of.MostParts ?? 0), round.GivesFacts);
}
