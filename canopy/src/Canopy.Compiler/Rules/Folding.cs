using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The general form on graphics cards. What a row does to what is carried is a map: from each state to the next one, with what it adds to each
// total. Doing one map after another is a map again, so threads combine those of many rows in any grouping, and then every row knows what is
// carried to it. If nothing is carried, each row is only looked at.
//
// A result that every row has goes to the place of its row. Where only some have one, a total counts them and says where each goes. If that
// is not possible, each row says whether it has one, and they are gathered afterwards. What goes to other rows' places has a pass of its own.

/// <summary>A state that a rule carries, and how many values it can have.</summary>
/// <param name="Place">Its place among those of the rule.</param>
[Table] public readonly partial record struct CarriedCount(Ref<Node> State, Ref<Owner> Owner, int Place, int Number);

/// <summary>A solution, its rule, and how many states that carries.</summary>
[Table] public readonly partial record struct SolutionStates(Ref<Node> Solution, Ref<Owner> Owner, int Count);

/// <summary>How many values the states of a rule before one have together, up to the largest number there is.</summary>
[Fact(Combine.Only)] public readonly partial record struct CarriedUpTo(Ref<Owner> Owner, int Place, long Count);

/// <summary>How many values all that is carried in a solution can have together.</summary>
[Fact(Combine.Any)] public readonly partial record struct StatesIn(Ref<Node> Solution, int Number);

/// <summary>A carried state as a digit of the number of all of them. The first counts for the least.</summary>
/// <param name="Number">How many values it has.</param>
/// <param name="Base">How much one of them counts for.</param>
[Fact(Combine.Any)] public readonly partial record struct DigitOf(Ref<Node> State, int Number, int Base);

[Repeat(BoundedBy = "how many states a rule carries")]
static class CarriedMultiplying
{
    [Rule] static Facts<CarriedUpTo> Begin(Table<SolutionStates> all) => from one in all.Rows select new CarriedUpTo(one.Owner, 0, 1);

    [Rule]
    static Facts<CarriedUpTo> Next(Table<CarriedUpTo> all, Table<CarriedCount> states) =>
        from one in all.Rows
        join state in states.Rows on new { one.Owner, one.Place } equals new { state.Owner, state.Place }
        select new CarriedUpTo(one.Owner, one.Place + 1, Math.Min(one.Count * state.Number, int.MaxValue));
}

/// <summary>A field of a result of a fold whose columns the kernels write after all others.</summary>
[Fact(Combine.Any)] public readonly partial record struct FoldLast(Ref<Partition> In, int Step, int Item, int Field);

[Stage(Reads = [typeof(CarriedCount), typeof(SolutionStates), typeof(Node), typeof(Owner), typeof(Together)], Rules = [typeof(CarriedMultiplying)])]
public static class StateCounting
{
    [Rule]
    static Facts<DigitOf> Digits(Table<CarriedCount> states, Table<CarriedUpTo> before) =>
        from state in states.Rows join one in before.Rows on new { state.Owner, state.Place } equals new { one.Owner, one.Place } select new DigitOf(state.State, state.Number, (int)one.Count);

    [Rule]
    static Facts<StatesIn> Solutions(Table<SolutionStates> all, Table<CarriedUpTo> before) =>
        from one in all.Rows join last in before.Rows on new { one.Owner, Place = one.Count } equals new { last.Owner, last.Place } select new StatesIn(one.Solution, (int)last.Count);
}

/// <summary>That something needs a total of the rows before a row, or anything else that is carried to it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsFromTotal(Ref<Node> Node);

[Fact(Combine.Any)] public readonly partial record struct IsFromCarried(Ref<Node> Node);

/// <summary>That a solution that goes over a range of each row of a table needs more of that row than its range.</summary>
[Fact(Combine.Any)] public readonly partial record struct UsesOwner(Ref<Node> Solved);

/// <summary>A solution that a graphics card runs.</summary>
/// <param name="Owner">The table whose rows it goes over, or whose ranges.</param>
[Fact(Combine.Any)] public readonly partial record struct Folding(Ref<Partition> In, int Step, Ref<Node> Solved, Ref<Declared> Owner);

/// <summary>Where a result is once the kernels have run.</summary>
/// <param name="IsAppended">Whether its facts come after those that others made, in columns of their own.</param>
/// <param name="Rows">How many there are, if so.</param>
/// <param name="IsTaken">Whether only those that are there were taken from the rows.</param>
/// <param name="Flags">Which rows have one, if <paramref name="IsFlagged"/>.</param>
/// <param name="Skipped">How many columns of the fact are not stored, since the row says them.</param>
/// <param name="IsNumbered">Whether the first column has a command of its own, as it only says which row it is.</param>
[Fact(Combine.Any)] public readonly partial record struct FoldedInto(Ref<Folding> Of, int Number, bool IsAppended, Label Rows, bool IsTaken, bool IsFlagged, Label Flags, int Skipped, bool IsNumbered);

/// <summary>That something is carried, if only how many rows have a result.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasMaps(Ref<Folding> Folding);

/// <summary>One of its results.</summary>
/// <param name="IsEvery">Whether every row has it.</param>
/// <param name="IsCounted">Whether a total says how many rows before a row have it.</param>
/// <param name="HasFlags">Whether each row says apart from it whether it has one.</param>
/// <param name="IsFinal">Whether its facts are in their order, and nothing else makes any.</param>
/// <param name="Pieces">For bytes: in how many pieces each row writes them.</param>
[Fact(Combine.Any)] public readonly partial record struct FoldedResult(
    Ref<Folding> Of, int Number, Ref<Node> Result, Landing Goes, bool IsEvery, bool IsCounted, bool HasFlags, bool IsFinal, int Pieces, Ref<Declared>? Input);

/// <summary>That a result that every row has says with its first column which row it is. No kernel writes that, and mostly nobody reads it.</summary>
[Fact(Combine.Any)] public readonly partial record struct LeavesOutRow(Ref<FoldedResult> Result);

[Fact(Combine.Sum)] public readonly partial record struct CountedIn(Ref<Folding> Folding, long Number);

/// <summary>That a graphics card has no room for the maps of some solution of a partition.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasTooManyStates(Ref<Partition> In);

/// <summary>How many results before one are counted.</summary>
[Fact(Combine.Sum)] public readonly partial record struct CountedBefore(Ref<FoldedResult> Result, long Number);

/// <summary>That some result is written in several pieces.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasPieces(Ref<Folding> Folding);

/// <summary>A column in which rows store something of a result.</summary>
/// <param name="Field">2 for what the result is made of, and 4 for what says which rows have it.</param>
[Fact(Combine.Any)] public readonly partial record struct StoredOf(Ref<FoldedResult> Result, int Field, int Part, Stored As);

/// <summary>One of the commands of a solution.</summary>
/// <param name="For">The result that it is for, if it is for one.</param>
[Fact(Combine.Any)] public readonly partial record struct FoldCommand(Ref<Folding> Of, int Number, CommandKind Do, Ref<FoldedResult>? For);

/// <summary>The numbers of the commands of a solution, and what they make.</summary>
static class Fold
{
    // The ranges that it goes over. If they cover the table, its rows are the rows, and only where each range begins has to be known. Else the
    // rows of all ranges are put next to each other.
    public const int Ranges = 0, HasRows = 1, WithRows = 2, Firsts = 3, Begins = 4, Members = 5, BeginsHere = 6;

    /// <summary>The first of the passes for what goes to other rows' places, one for each result. All before it are for ranges.</summary>
    public const int Update = 8;

    /// <summary>The fold itself, and after it two for each result.</summary>
    public const int All = 600, After = 601;

    /// <summary>What a kernel of a graphics card finds the shape of a fold by: how many rows threads that run together take, and how long maps and what is carried to a row are.</summary>
    /// <param name="wide">How many totals have 64 bits.</param>
    /// <param name="narrow">How many have 32 bits.</param>
    public static int GroupRows(Target target, int states, int wide, int narrow) =>
        target == Target.Cuda ? 256 * CudaRowsInLane : FitsInGroup(256, states, wide, narrow) ? 256 * WgslRowsInThread : FitsInGroup(64, states, wide, narrow) ? 64 * WgslRowsInThread : 0;

    /// <summary>How many rows one lane or thread takes.</summary>
    public const int CudaRowsInLane = 8, WgslRowsInThread = 4;

    /// <summary>The most memory a workgroup of WebGPU has on every device, in words.</summary>
    const int WordsInGroup = 4096;

    static bool FitsInGroup(int threads, int states, int wide, int narrow) => (long)threads * (states + 1) * StartWords(Target.WebGpu, wide, narrow) <= WordsInGroup;

    /// <summary>The most words of a map of CUDA. Eight of them must fit in what a block shares.</summary>
    const int MostInMap = 512;

    /// <summary>What a map of CUDA's says about its states is one number for up to 8 of them, a number of 64 bits for up to 16, and one for each else.</summary>
    public static StateForm FormOf(int states) => states <= 8 ? StateForm.Word : states <= 16 ? StateForm.Wide : StateForm.Each;

    static int BytesOfStates(int states) => FormOf(states) switch { StateForm.Word => 4, StateForm.Wide => 8, _ => 4 * states };

    /// <summary>The words that some bytes are. They are whole words of 64 bits where a number is that long.</summary>
    static int WordsOf(int bytes, bool hasWide) => hasWide ? (bytes + 7) / 8 * 2 : bytes / 4;

    /// <summary>Whether this device has room for the maps of so many states.</summary>
    public static bool Fits(Target target, int states, int wide, int narrow) =>
        target == Target.Cuda
            ? WordsOf((8 * wide + 4 * narrow) * states + BytesOfStates(states), wide > 0 || FormOf(states) == StateForm.Wide) <= MostInMap
            : GroupRows(target, states, wide, narrow) > 0;

    /// <summary>
    /// Whether each state has statements of its own, or one loop goes over them. WebGPU picks among few by comparing with each, and CUDA writes
    /// more out.
    /// </summary>
    public static bool IsWrittenOut(Target target, int states) => states <= (target == Target.Cuda ? 16 : 8);

    public static int StartWords(Target target, int wide, int narrow) => target == Target.Cuda && wide > 0 ? (4 + 8 * wide + 4 * narrow + 7) / 8 * 2 : 1 + 2 * wide + narrow;

    public static int MapWords(Target target, int states, int wide, int narrow) =>
        target == Target.Cuda && wide > 0 ? ((4 + 8 * wide + 4 * narrow) * states + 7) / 8 * 2 : (1 + 2 * wide + narrow) * states;

    // Names.

    static Label Made(Parameter by, int solution, int number, int part) => new(by, Times.Of(solution, number), part);

    public static Label Start(int solution, int part) => Made(Parameter.ApplyWrites, solution, Ranges, part);

    public static Label OwnerOf(int solution) => Made(Parameter.ExpandOwner, solution, Members, 0);

    public static Label RowOf(int solution) => Made(Parameter.ExpandRow, solution, Members, 0);

    /// <summary>What says that a range begins at a row, if it is not negative.</summary>
    public static Label BeginsAt(int solution, bool isCovered) => isCovered ? Made(Parameter.ScatterResult, solution, Begins, 0) : Made(Parameter.ApplyWrites, solution, BeginsHere, 1);

    /// <summary>One of the columns that a result is stored in, as each row makes it.</summary>
    public static Label Column(int solution, bool hasMaps, int result, int part) => Made(hasMaps ? Parameter.FoldResults : Parameter.ApplyWrites, solution, All, Labels.InRecord(result, 2, part));

    /// <summary>What says which rows have it.</summary>
    public static Label Flags(int solution, bool hasMaps, int result) =>
        hasMaps ? Made(Parameter.FoldResults, solution, All, Labels.InRecord(result, 4, 0)) : Made(Parameter.ApplyWrites, solution, All, Labels.InRecord(LastResult + result, 2, 1));

    const int LastResult = 8000;

    /// <summary>How many rows have it.</summary>
    public static Label Counted(int solution, int result) => Made(Parameter.FoldResults, solution, All, Labels.InRecord(result, 1, 0));

    public static Label Kept(int solution, int result) => Made(Parameter.KeepKept, solution, After + 2 * result, 0);

    /// <summary>The first column of a result that every row has, which says which row it is.</summary>
    public static Label Numbers(int solution, int result) => Made(Parameter.ScatterResult, solution, After + 2 * result, 0);

    public static Label Index(int solution, int result) => Made(Parameter.KeepIndex, solution, After + 2 * result, 0);

    public static Label Taken(int solution, int result, int part) => Made(Parameter.TakeTo, solution, After + 2 * result + 1, part);

    /// <summary>The bytes that a result writes, and how many.</summary>
    public static Label Bytes(int solution, int result) => Made(Parameter.WriteBytesOutput, solution, After + 2 * result + 1, 0);

    public static Label Size(int solution, int result) => Made(Parameter.WriteBytesSize, solution, After + 2 * result + 1, 0);
}

[Stage(
    Reads = [
        typeof(Partition), typeof(DividedRule), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(byte), typeof(TableColumn),
        typeof(FactIn), typeof(Slot), typeof(StatesIn), typeof(PiecesIn), typeof(UsesVariable), typeof(RowOfAll), typeof(TotalsOf), typeof(Carries), typeof(StatesOf)],
    Rules = [typeof(Leaning)])]
public static class FoldDividing
{
    // Rows.

    [Rule]
    static Facts<UsesOwner> Owners(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Solved && part.Role > 0
        from rows in part.Of.First
        where rows.Kind == NodeKind.Expand
        from owner in rows.First
        from row in owner.First
        where part.Part.UsesVariable.Contains(row)
        select new UsesOwner(part.Of);

    [Rule]
    static Facts<Folding> Foldings(Table<DividedRule> rules) =>
        from one in rules.Rows
        where one.In.Target != Target.Cpu && one.Rule.Root.Kind == NodeKind.Solved
        from rows in one.Rule.Root.First
        from table in rows.Kind == NodeKind.Scan ? rows.Declared : rows.First is { } owner ? owner.Declared : null
        select new Folding(one.In, one.Step, one.Rule.Root, table);

    [Rule]
    static Facts<HasTooManyStates> TooMany(Table<Folding> all) =>
        from one in all.Rows where !Fold.Fits(one.In.Target, one.Solved.StatesOf ?? 1, Wide(one), (int)one.CountedIn) select new HasTooManyStates(one.In);

    static bool IsOver(Ref<Folding> one) => one.Solved.First is { } rows && rows.Kind == NodeKind.Expand;

    /// <summary>Whether the rows are those of a table, which the ranges cover.</summary>
    static bool IsCovered(Ref<Folding> one) => IsOver(one) && one.Solved.RowOfAll is not null && !one.Solved.UsesOwner;

    static Label RowsOf(Ref<Folding> one) =>
        !IsOver(one) ? new(Parameter.TableRows, one.Owner.Number, 0) : IsCovered(one) ? Carrying.RowsThrough(one.Solved) : new(Parameter.ExpandExpanded, Times.Of(one.Solved.Number, Fold.Members), 0);

    [Rule]
    static Facts<HeldFor> OwnRow(Table<Folding> all) =>
        from one in all.Rows
        from rows in one.Solved.First
        from row in rows.Kind == NodeKind.Scan ? rows.First : rows.Third
        select new HeldFor(one.In, one.Solved, row, IsOver(one) && !IsCovered(one) ? Located.Columns : Located.Row, Fold.RowOf(one.Solved.Number));

    [Rule]
    static Facts<HeldFor> OwnerRow(Table<Folding> all) =>
        from one in all.Rows
        where IsOver(one) && one.Solved.UsesOwner
        from rows in one.Solved.First
        from owner in rows.First
        from row in owner.First
        select new HeldFor(one.In, one.Solved, row, Located.Columns, Fold.OwnerOf(one.Solved.Number));

    // Results.

    [Rule]
    static Facts<FoldedResult> Written(Table<Folding> all, Table<Inside> parts, Table<PiecesIn> pieces) =>
        from one in all.Rows
        join part in parts.Rows on one.Solved equals part.Of
        where part.Part.Kind == NodeKind.Result
        join piece in pieces.Rows on part.Part.Second equals piece.Output
        let isEvery = Carrying.IsAlways(part.Part.First)
        let isTotal = IsTotal(part.Part.First)
        select new FoldedResult(one, part.Place, part.Part, Landing.Bytes, isEvery, !isEvery && !isTotal, !isEvery && isTotal, false, piece.Number, piece.Input);

    static bool IsTotal(Ref<Node>? node) => node is { } known && known.IsFromTotal;

    static bool IsCarried(Ref<Node>? node) => node is { } known && known.IsFromCarried;

    static Landing PlaceOf(Ref<FactIn> fact, bool isOnce, Ref<Node> result) =>
        fact.HasPlaces && !isOnce && !IsCarried(result.First) && !IsCarried(result.Second) ? Landing.Place : fact.IsDirect && isOnce ? Landing.OwnPlace : Landing.Next;

    [Rule]
    static Facts<FoldedResult> Made(Table<Folding> all, Table<Inside> parts, Table<FactIn> facts, Table<Inside> columns) =>
        from one in all.Rows
        join part in parts.Rows on one.Solved equals part.Of
        where part.Part.Kind == NodeKind.Result
        from output in part.Part.Second
        from table in output.Declared
        join fact in facts.Rows on new { one.In, Fact = table } equals new { fact.In, fact.Fact }
        join column in columns.Rows on new { Of = output, Place = 0 } equals new { column.Of, column.Place }
        let isOnce = fact.IsOfOneRule && one.Solved.RowOfAll == column.Part
        let goes = PlaceOf(fact, isOnce, part.Part)
        let isEvery = Carrying.IsAlways(part.Part.First)
        let isCounted = goes == Landing.Next && !isEvery && !IsTotal(part.Part.First)
        select new FoldedResult(
            one, part.Place, part.Part, goes, isEvery, isCounted, goes != Landing.Place && !isEvery && !isCounted && !(goes == Landing.OwnPlace && IsReference(table)), isOnce && goes == Landing.Next && table.Combine != Combining.Union, 1, null);

    static Label RowsInto(Ref<FoldedResult> one) =>
        one.HasFlags ? Fold.Kept(one.Of.Solved.Number, one.Number) : one.IsCounted ? Fold.Counted(one.Of.Solved.Number, one.Number) : RowsOf(one.Of);

    [Rule]
    static Facts<FoldedInto> Into(Table<FoldedResult> results) =>
        from one in results.Rows
        where one.Goes != Landing.Bytes
        select new FoldedInto(
            one.Of, one.Number, one.Goes == Landing.Next, RowsInto(one), one.HasFlags, !one.IsEvery && one.HasFlags, Fold.Flags(one.Of.Solved.Number, one.Of.HasMaps, one.Number),
            one.Goes == Landing.OwnPlace ? 1 : 0, one.LeavesOutRow);

    [Rule]
    static Facts<LeavesOutRow> Rows(Table<FoldedResult> results, Table<Inside> columns) =>
        from one in results.Rows
        where one.Goes == Landing.Next && one.IsEvery && !one.Of.HasMaps && one.Result.Second is { } output && output.Declared is { } fact && fact.Columns.Count > 1
        join column in columns.Rows on new { Of = one.Result.Second, Place = 0 } equals new { Of = (Ref<Node>?)column.Of, column.Place }
        where one.Of.Solved.RowOfAll == column.Part
        select new LeavesOutRow(one);

    [Rule] static Facts<FoldCommand> Numbered(Table<LeavesOutRow> all) => from one in all select new FoldCommand(one.Result.Of, Fold.After + 2 * one.Result.Number, CommandKind.Scatter, one.Result);

    [Rule] static Facts<CountedIn> CountsIn(Table<FoldedResult> results) => from one in results where one.IsCounted select new CountedIn(one.Of, 1);

    [Rule]
    static Facts<CountedBefore> Before(Table<FoldedResult> results, Table<FoldedResult> others) =>
        from one in results.Rows
        where one.IsCounted
        join other in others.Rows on one.Of equals other.Of
        where other.IsCounted && other.Number < one.Number
        select new CountedBefore(one, 1);

    [Rule] static Facts<HasPieces> Several(Table<FoldedResult> results) => from one in results where one.Pieces > 1 select new HasPieces(one.Of);

    [Rule] static Facts<HasMaps> ByCount(Table<FoldedResult> results) => from one in results where one.IsCounted select new HasMaps(one.Of);

    [Rule]
    static Facts<HasMaps> ByParts(Table<Folding> all, Table<Inside> parts) =>
        from one in all.Rows join part in parts.Rows on one.Solved equals part.Of where part.Part.Kind is NodeKind.CarriedTotal or NodeKind.CarriedState select new HasMaps(one);

    // Commands.

    static CommandKind KindOf(Ref<Folding> one, int number) =>
        !IsOver(one) ? CommandKind.Unsupported
        : number == Fold.Ranges ? CommandKind.Apply
        : IsCovered(one) ? (number switch { Fold.HasRows => CommandKind.Apply, Fold.WithRows => CommandKind.Keep, Fold.Firsts => CommandKind.Take, Fold.Begins => CommandKind.Scatter, _ => CommandKind.Unsupported })
        : number == Fold.Members ? CommandKind.Expand : number == Fold.BeginsHere ? CommandKind.Apply : CommandKind.Unsupported;

    [Rule]
    static Facts<FoldCommand> ForRows(Table<Folding> all) =>
        from one in all.Rows from slot in one.In.Slots.Part(0, Fold.Update).Rows let kind = KindOf(one, slot.Number) where kind != CommandKind.Unsupported select new FoldCommand(one, slot.Number, kind, null);

    [Rule]
    static Facts<FoldCommand> Itself(Table<FoldedResult> results) =>
        from one in results where one.Goes != Landing.Place select new FoldCommand(one.Of, Fold.All, one.Of.HasMaps ? CommandKind.Fold : CommandKind.Apply, null);

    [Rule] static Facts<FoldCommand> ToPlaces(Table<FoldedResult> results) => from one in results.Rows where one.Goes == Landing.Place select new FoldCommand(one.Of, Fold.Update + one.Number, CommandKind.Update, one);

    /// <summary>Whether the value of a fact is a reference. That says by itself whether it is there.</summary>
    static bool IsReference(Ref<Declared> fact) => fact.Columns.At(fact.Keys) is { } value && value.Type.Form == TypeForm.Ref;

    [Rule]
    static Facts<FoldCommand> Gathered(Table<FoldedResult> results) =>
        from one in results.Rows where one.Goes != Landing.OwnPlace && one.HasFlags select new FoldCommand(one.Of, Fold.After + 2 * one.Number, CommandKind.Keep, one);

    [Rule]
    static Facts<FoldCommand> Finished(Table<FoldedResult> results) =>
        from one in results.Rows
        where one.Goes == Landing.Bytes || (one.Goes == Landing.Next && one.HasFlags)
        select new FoldCommand(one.Of, Fold.After + 2 * one.Number + 1, one.Goes == Landing.Bytes ? CommandKind.WriteBytes : CommandKind.Take, one);

    static Time TimeOf(Ref<FoldCommand> one) => new(one.Of.Step, Times.Of(one.Of.Solved.Number, one.Number), 0);

    [Rule] static Facts<Command> Commands(Table<FoldCommand> all) => from one in all.Rows select new Command(one.Of.In, TimeOf(one), one.Do, null);

    // Arguments.

    internal static Label BodyOf(Ref<FoldCommand> one) => new(Parameter.ApplyKernel, Times.Of(one.Of.Solved.Number, one.Number), 0);

    internal static bool HasKernel(CommandKind kind) => kind is CommandKind.Apply or CommandKind.Update or CommandKind.Fold;

    /// <summary>The rows that a command goes over.</summary>
    static Label Over(Ref<FoldCommand> one) =>
        one.Number is Fold.Ranges or Fold.HasRows or Fold.WithRows or Fold.Members ? new(Parameter.TableRows, one.Of.Owner.Number, 0)
        : one.Number is Fold.Firsts or Fold.Begins ? new(Parameter.KeepKept, Times.Of(one.Of.Solved.Number, Fold.WithRows), 0)
        : one.Do == CommandKind.Take && one.For is { } result ? Fold.Kept(one.Of.Solved.Number, result.Number) : RowsOf(one.Of);

    static int Wide(Ref<Folding> one) => (int)one.Solved.TotalsOf;

    static Handed WithKernel(Ref<FoldCommand> one, int number)
    {
        var place = number - 2 - (one.Do == CommandKind.Apply ? 1 : 0);
        var states = one.Of.Solved.StatesOf ?? 1;
        var narrow = (int)one.Of.CountedIn;
        if (number == 0) return Hand.Kernel(one.Do == CommandKind.Apply ? KernelForm.Each : one.Do == CommandKind.Update ? KernelForm.SharedChange : KernelForm.Fold, BodyOf(one));
        if (number == 1) return Hand.Count(Over(one));
        if (place < 0) return Hand.Number(1);
        if (place == 0) return Hand.ColumnsRead();
        if (place == 1) return Hand.CountsRead();
        if (one.Do == CommandKind.Apply) return place == 3 && one.Number == Fold.All && one.Of.HasPieces ? new(Giving.LastList, Labels.One(), Stored.Narrow, 0) : Hand.Nothing();
        if (one.Do != CommandKind.Fold) return Hand.Nothing();
        return place switch
        {
            2 => Hand.Number(Fold.GroupRows(one.Of.In.Target, states, Wide(one.Of), narrow)),
            3 => Hand.Number(Fold.MapWords(one.Of.In.Target, states, Wide(one.Of), narrow)),
            4 => Hand.Number(Fold.StartWords(one.Of.In.Target, Wide(one.Of), narrow)),
            _ => Hand.Nothing(),
        };
    }

    static Handed WithoutKernel(Ref<FoldCommand> one, int number)
    {
        var n = one.Of.Solved.Number;
        var kept = Times.Of(n, Fold.WithRows);
        return one.Do switch
        {
            CommandKind.Keep => number switch
            {
                0 => Hand.Column(one.For is { } result ? Fold.Flags(n, one.Of.HasMaps, result.Number) : new Label(Parameter.ApplyWrites, Times.Of(n, Fold.HasRows), 1)),
                1 => Hand.Count(Over(one)), 2 => Hand.NewCount(), 3 => Hand.NewColumn(Stored.Narrow), _ => Hand.Nothing(),
            },
            CommandKind.Take => number switch { 0 => Hand.Column(one.For is { } result ? Fold.Index(n, result.Number) : new Label(Parameter.KeepIndex, kept, 0)), 1 => Hand.Count(Over(one)), _ => Hand.Nothing() },
            CommandKind.Scatter when one.For is not null => number switch
            {
                0 or 1 => Hand.Column(Labels.RowNumber()), 2 or 3 => Hand.Count(RowsOf(one.Of)), 4 => Hand.NewColumn(Stored.Narrow), 5 => Hand.Said(Giving.Null), 6 => Hand.Flag(true), _ => Hand.Nothing(),
            },
            CommandKind.Scatter => number switch
            {
                0 => Hand.Column(new Label(Parameter.TakeTo, Times.Of(n, Fold.Firsts), 1)), 1 => Hand.Column(Labels.RowNumber()), 2 => Hand.Count(Over(one)), 3 => Hand.Count(RowsOf(one.Of)),
                4 => Hand.NewColumn(Stored.Narrow), 5 => Hand.Number(-1), _ => Hand.Nothing(),
            },
            CommandKind.Expand => number switch
            {
                0 => Hand.Column(Fold.Start(n, 1)), 1 => Hand.Column(Fold.Start(n, 2)), 2 => Hand.Count(Over(one)), 3 => Hand.NewCount(), 4 or 5 => Hand.NewColumn(Stored.Narrow), _ => Hand.Nothing(),
            },
            CommandKind.WriteBytes => number switch
            {
                0 => Hand.Count(one.For is { } result && result.IsCounted ? Fold.Counted(n, result.Number) : Over(one)), 1 => Hand.Number(one.For is { } result ? result.Pieces : 0),
                2 or 3 or 4 or 5 => Hand.Column(Fold.Column(n, one.Of.HasMaps, one.For is { } result ? result.Number : 0, number - 1)),
                6 => one.For is { } result && result.Input is { } bytes ? Hand.Column(new Label(Parameter.TableColumn, bytes.Number, Labels.PartOf(0, 0))) : Hand.Number(-1),
                7 => Hand.NewCount(), 8 => Hand.NewColumn(Stored.Text), _ => Hand.Nothing(),
            },
            _ => Hand.Nothing(),
        };
    }

    [Rule]
    static Facts<Argument> Single(Table<FoldCommand> all) =>
        from one in all.Rows
        from slot in one.Of.In.Slots.Part(0, 9).Rows
        let value = HasKernel(one.Do) ? WithKernel(one, slot.Number) : WithoutKernel(one, slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(one.Of.In, TimeOf(one), (Parameter)(32 * (int)one.Do) + slot.Number, 0, 0, 0, value, null);

    /// <summary>What is computed for the ranges.</summary>
    [Rule]
    static Facts<Argument> ForRanges(Table<FoldCommand> all) =>
        from one in all.Rows
        where one.Number < Fold.Update && one.Do is CommandKind.Apply or CommandKind.Take
        from slot in one.Of.In.Slots.Part(1, one.Number == Fold.Ranges ? 2 : 1).Rows
        select new Argument(one.Of.In, TimeOf(one), one.Do == CommandKind.Apply ? Parameter.ApplyWrites : Parameter.TakeTo, 0, 0, slot.Number, Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Argument> TakenFirsts(Table<FoldCommand> all) =>
        from one in all.Rows where one.Number == Fold.Firsts select new Argument(one.Of.In, TimeOf(one), Parameter.TakeFrom, 0, 0, 1, Hand.Column(Fold.Start(one.Of.Solved.Number, 1)), null);

    // What the fold is told of each result: its row count, its columns, which word of what is carried counts its rows, its flags, and its pieces.

    static Time AtAll(Ref<FoldedResult> one) => new(one.Of.Step, Times.Of(one.Of.Solved.Number, Fold.All), 0);

    static Handed FieldOf(Ref<FoldedResult> one, int field) => field switch
    {
        0 => new Handed(Giving.Record, Labels.One(), Stored.Narrow, 0),
        1 => one.IsCounted ? Hand.NewCount() : Hand.Count(RowsOf(one.Of)),
        2 => new Handed(Giving.List, Labels.One(), Stored.Narrow, 0),
        3 => Hand.Number(one.IsCounted ? 1 + 2 * Wide(one.Of) + (int)one.CountedBefore : -1),
        4 => one.HasFlags ? Hand.NewColumn(Stored.Narrow) : Hand.Number(-1),
        _ => Hand.Number(one.Pieces),
    };

    [Rule]
    static Facts<Argument> Results(Table<FoldedResult> results) =>
        from one in results.Rows
        where one.Goes != Landing.Place && one.Of.HasMaps
        from slot in one.Of.In.Slots.Part(0, 6).Rows
        select new Argument(one.Of.In, AtAll(one), Parameter.FoldResults, one.Number, slot.Number, 0, FieldOf(one, slot.Number), null);

    // The columns that rows store something of a result in. Without a fold they are all in one list, and what says which rows have a result
    // comes last.

    [Rule]
    static Facts<StoredOf> FactColumns(Table<FoldedResult> results, Table<TableColumn> columns) =>
        from one in results.Rows
        where one.Goes is Landing.Next or Landing.OwnPlace
        from output in one.Result.Second
        from fact in output.Declared
        join column in columns.Rows on fact equals column.Table
        where (one.Goes == Landing.Next && !one.LeavesOutRow) || column.Column > 0
        select new StoredOf(one, 2, Labels.PartOf(column.Column, column.Leaf), column.As);

    [Rule] static Facts<StoredOf> PieceColumns(Table<FoldedResult> results) => from one in results.Rows where one.Goes == Landing.Bytes from slot in one.Of.In.Slots.Part(1, 4).Rows select new StoredOf(one, 2, slot.Number, Stored.Narrow);

    [Rule] static Facts<StoredOf> FlagColumns(Table<FoldedResult> results) => from one in results.Rows where !one.Of.HasMaps && one.HasFlags select new StoredOf(one, 4, 1, Stored.Narrow);

    // What says which rows have a result is written after the columns of all results.
    [Rule]
    static Facts<FoldLast> Last(Table<StoredOf> all) =>
        from one in all.Rows where one.Field == 4 && one.Result.Of.HasMaps select new FoldLast(one.Result.Of.In, AtAll(one.Result).Step, one.Result.Number, one.Field);

    static int PlaceIn(Ref<StoredOf> one) =>
        one.Result.Of.HasMaps ? one.Part : one.Field == 4 ? Fold.Flags(one.Result.Of.Solved.Number, false, one.Result.Number).Part : Fold.Column(one.Result.Of.Solved.Number, false, one.Result.Number, one.Part).Part;

    [Rule]
    static Facts<Argument> StoredColumns(Table<StoredOf> all) =>
        from one in all.Rows
        let hasMaps = one.Result.Of.HasMaps
        select new Argument(
            one.Result.Of.In, AtAll(one.Result), hasMaps ? Parameter.FoldResults : Parameter.ApplyWrites, hasMaps ? one.Result.Number : 0, hasMaps ? one.Field : 0, PlaceIn(one), Hand.NewColumn(one.As), null);

    /// <summary>How many entries each of these has for a row, if that is not one for all.</summary>
    [Rule]
    static Facts<Argument> Scales(Table<StoredOf> all) =>
        from one in all.Rows
        where one.Result.Of.HasPieces && !one.Result.Of.HasMaps
        select new Argument(one.Result.Of.In, AtAll(one.Result), Parameter.ApplyScales, 0, 0, PlaceIn(one), Hand.Number(one.Field == 4 ? 1 : one.Result.Pieces), null);

    // What is left of a result that not every row has.

    [Rule]
    static Facts<Argument> TakenColumns(Table<FoldCommand> all, Table<TableColumn> columns) =>
        from one in all.Rows
        where one.Do == CommandKind.Take
        from result in one.For
        from output in result.Result.Second
        from fact in output.Declared
        join column in columns.Rows on fact equals column.Table
        from slot in one.Of.In.Slots.Part(0, 2).Rows
        let part = Labels.PartOf(column.Column, column.Leaf)
        select new Argument(
            one.Of.In, TimeOf(one), slot.Number == 0 ? Parameter.TakeFrom : Parameter.TakeTo, 0, 0, part,
            slot.Number == 0 ? Hand.Column(Fold.Column(one.Of.Solved.Number, one.Of.HasMaps, result.Number, part)) : Hand.NewColumn(column.As), null);

    [Rule]
    static Facts<ChangesPlaces> Changed(Table<FoldCommand> all) =>
        from one in all.Rows where one.Do == CommandKind.Update from result in one.For from output in result.Result.Second from fact in output.Declared select new ChangesPlaces(one.Of.In, TimeOf(one), Parameter.UpdateChanges, 0, fact);

    [Rule]
    static Facts<Doing> Bodies(Table<FoldCommand> all) => from one in all.Rows where HasKernel(one.Do) select new Doing(one.Of.In, BodyOf(one), 0, Task.Fold, one.Of.Solved, one.Number);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Leaning
{
    // A total and a state are parts of what defines them, and what is defined by something that needs a total needs it too.

    static bool Defines(Ref<Inside> part) =>
        part.Of.Kind is NodeKind.Named or NodeKind.CarriedTotal ? part.Role == 0 : part.Of.Kind == NodeKind.CarriedState && part.Role is 0 or 1;

    [Rule] static Facts<IsFromTotal> Totals(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.CarriedTotal select new IsFromTotal(node);

    [Rule] static Facts<IsFromCarried> Carried(Table<Node> nodes) => from node in nodes.Rows where node.Kind is NodeKind.CarriedTotal or NodeKind.CarriedState select new IsFromCarried(node);

    [Rule] static Facts<IsFromTotal> DefinedByTotal(Table<Inside> parts) => from part in parts.Rows where Defines(part) && part.Of.IsFromTotal select new IsFromTotal(part.Part);

    [Rule] static Facts<IsFromCarried> DefinedByCarried(Table<Inside> parts) => from part in parts.Rows where Defines(part) && part.Of.IsFromCarried select new IsFromCarried(part.Part);

    [Rule] static Facts<IsFromTotal> WithTotal(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind != NodeKind.Solved && part.Part.IsFromTotal select new IsFromTotal(part.Of);

    [Rule] static Facts<IsFromCarried> WithCarried(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind != NodeKind.Solved && part.Part.IsFromCarried select new IsFromCarried(part.Of);
}

/// <summary>That a command gives something to the places that rows have for a fact.</summary>
/// <param name="As">The list of the columns that it changes.</param>
/// <param name="Number">Which of several facts it is.</param>
[Fact(Combine.Any)] public readonly partial record struct ChangesPlaces(Ref<Partition> In, Time At, Parameter As, int Number, Ref<Declared> Fact);

/// <summary>What is changed at the places of rows: the value, and what says that there is one. A reference says that itself.</summary>
[Stage(Reads = [typeof(ChangesPlaces), typeof(Partition), typeof(Slot), typeof(Declared), typeof(Name), typeof(Field), typeof(Typed), typeof(TableColumn), typeof(byte)])]
public static class ChangingPlaces
{
    [Rule]
    static Facts<Argument> Values(Table<ChangesPlaces> all, Table<TableColumn> columns) =>
        from one in all.Rows
        join column in columns.Rows on new { Table = one.Fact, Column = one.Fact.Keys } equals new { column.Table, column.Column }
        select new Argument(one.In, one.At, one.As, 0, 0, Labels.PartOf(one.Number, column.Leaf), Hand.Column(new Label(Parameter.PlaceValue, one.Fact.Number, column.Leaf + 1)), null);

    static bool SaysItself(Ref<Declared> fact) => fact.Combine == Combining.Only && fact.Columns.At(fact.Keys) is { } value && value.Type.Form == TypeForm.Ref;

    [Rule]
    static Facts<Argument> Marks(Table<ChangesPlaces> all) =>
        from one in all where !SaysItself(one.Fact) select new Argument(one.In, one.At, one.As, 0, 0, Labels.PartOf(one.Number, 63), Hand.Column(new Label(Parameter.PlaceIsThere, one.Fact.Number, 0)), null);
}
