using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What a back end does to run a pipeline: commands, one after another, and the columns and row counts that they work with. Rules say all of
// this in facts, and so does the C# that is left, in tables that have the same columns.
//
// Nothing gets a number from whoever makes it. A column, a row count or a kernel has a label, which says what it is for and follows from the
// plan. So a rule can name what another one makes without looking for it. The numbers that a schedule has are the places of the labels in
// their order, and rules find them at the end. In the same way a command has a time, which says after what it comes.

/// <summary>What a command does: the name of its record in <c>Canopy.Parallel</c>, which says what it needs and what it makes.</summary>
public enum CommandKind
{
    Unsupported, Apply, Keep, Expand, Sort, Divide, Pick, PickBest, GroupTotal, RunningTotal, Take, Concat, Scatter, Collapse, Gather, Fold, Produce, Along, Climb,
    Ascend, Rise, Walk, Emplace, Chain, Compact, Settle, Merge, Cover, Prefer, Update, Either, Quotient, Push, Unpack, Count, Mark, Loop, Break, Carry, Tally, MustEqual,
    WriteBytes, Flow, Advance, Lookup, Compose, Close,
}

/// <summary>
/// What an argument of a command is: the name of the command and that of the parameter. Those of one command follow each other as they do in
/// its record, from a multiple of 32 on.
/// </summary>
public enum Parameter
{
    UnsupportedWhat = 32 * (int)CommandKind.Unsupported,
    ApplyKernel = 32 * (int)CommandKind.Apply, ApplyRows, ApplyScale, ApplyReads, ApplyCounts, ApplyWrites, ApplyScales,
    KeepFlags = 32 * (int)CommandKind.Keep, KeepRows, KeepKept, KeepIndex,
    ExpandStart = 32 * (int)CommandKind.Expand, ExpandCount, ExpandRows, ExpandExpanded, ExpandOwner, ExpandRow, ExpandPlaces,
    SortWords = 32 * (int)CommandKind.Sort, SortRows, SortOrder, SortTurns, SortHalves,
    DivideWords = 32 * (int)CommandKind.Divide, DivideOrder, DivideRows, DivideGroups, DivideStart,
    PickOrder = 32 * (int)CommandKind.Pick, PickStart, PickGroups, PickLast, PickRow,
    PickBestWords = 32 * (int)CommandKind.PickBest, PickBestOrder, PickBestRows, PickBestStart, PickBestGroups, PickBestLast, PickBestRow,
    GroupTotalValue = 32 * (int)CommandKind.GroupTotal, GroupTotalOrder, GroupTotalRows, GroupTotalStart, GroupTotalGroups, GroupTotalTotal,
    RunningTotalAmount = 32 * (int)CommandKind.RunningTotal, RunningTotalRows, RunningTotalBefore,
    TakeIndex = 32 * (int)CommandKind.Take, TakeRows, TakeFrom, TakeTo,
    ConcatRows = 32 * (int)CommandKind.Concat, ConcatFrom, ConcatTotal, ConcatTo,
    ScatterAt = 32 * (int)CommandKind.Scatter, ScatterValue, ScatterRows, ScatterPlaces, ScatterResult, ScatterRest, ScatterIsWhole,
    CollapseFrom = 32 * (int)CommandKind.Collapse, CollapseTo, CollapseLinks, CollapseRows, CollapseGroup, CollapseIsEitherWay,
    GatherKey = 32 * (int)CommandKind.Gather, GatherValue, GatherRows, GatherPlaces, GatherStart, GatherMembers, GatherInOrder,
    FoldKernel = 32 * (int)CommandKind.Fold, FoldRows, FoldReads, FoldCounts, FoldGroupRows, FoldMapWords, FoldStartWords, FoldResults,
    ProduceKernel = 32 * (int)CommandKind.Produce, ProduceRows, ProduceReads, ProduceCounts, ProduceMade, ProduceWrites, ProduceChanges, ProduceIsSet, ProduceInto, ProduceWords, ProduceFolds,
    AlongKernel = 32 * (int)CommandKind.Along, AlongMeasure, AlongRows, AlongReads, AlongCounts, AlongStates, AlongTotals, AlongResults, AlongChanges, AlongClass, AlongBefore, AlongClassify, AlongAfter,
    ClimbKernel = 32 * (int)CommandKind.Climb, ClimbRows, ClimbReads, ClimbCounts, ClimbLink, ClimbDone, ClimbWrites, ClimbLoops,
    AscendKernel = 32 * (int)CommandKind.Ascend, AscendRows, AscendReads, AscendCounts, AscendLink, AscendStart, AscendMembers, AscendWaits, AscendWrites, AscendLoops,
    RiseKernel = 32 * (int)CommandKind.Rise, RiseRows, RiseReads, RiseCounts, RiseLink, RiseWords, RiseStart, RiseWrites, RiseLoops,
    WalkFrom = 32 * (int)CommandKind.Walk, WalkLink, WalkRows, WalkMarks, WalkLoops,
    EmplaceKernel = 32 * (int)CommandKind.Emplace, EmplaceRows, EmplaceReads, EmplaceCounts, EmplaceSizes, EmplaceMade, EmplaceWrites, EmplaceFindsSizes,
    ChainKernel = 32 * (int)CommandKind.Chain, ChainRows, ChainReads, ChainCounts, ChainWords, ChainHeads, ChainNext,
    CompactKernel = 32 * (int)CommandKind.Compact, CompactRows, CompactReads, CompactCounts, CompactMade, CompactWrites,
    SettleRows = 32 * (int)CommandKind.Settle, SettleFrom, SettleWords, SettleCombine, SettleKeyRows, SettleMade, SettleTo, SettleIndex, SettleProblem,
    MergeFact = 32 * (int)CommandKind.Merge, MergeKeyWords, MergeValueWords, MergeCombine, MergeLimit, MergeNesting, MergeKeyRows, MergeRows, MergeWords, MergeFrom,
    MergeKnownRows, MergeKnown, MergeIndex, MergeFirst, MergeCount, MergeNext, MergeNewRows, MergeNew, MergeChangedRows, MergeChanged, MergeProblem, MergeTooDeep,
    MergeSlots, MergeHeld, MergeStamps,
    CoverFact = 32 * (int)CommandKind.Cover, CoverKeyRows, CoverColumns,
    PreferFacts = 32 * (int)CommandKind.Prefer, PreferIsLargest, PreferImproving, PreferLists,
    UpdateKernel = 32 * (int)CommandKind.Update, UpdateRows, UpdateReads, UpdateCounts, UpdateChanges,
    EitherRows = 32 * (int)CommandKind.Either, EitherCondition, EitherResult, EitherIfNone,
    QuotientRows = 32 * (int)CommandKind.Quotient, QuotientBy, QuotientResult,
    PushKernel = 32 * (int)CommandKind.Push, PushFacts, PushReads, PushCounts, PushMarks, PushChanged, PushNews, PushRounds, PushTimes, PushSpreads, PushLinks, PushImproving, PushSearches, PushFound, PushParameters, PushRows, PushValues,
    UnpackBits = 32 * (int)CommandKind.Unpack, UnpackWords, UnpackKept, UnpackIndex,
    CountKernel = 32 * (int)CommandKind.Count, CountRows, CountReads, CountCounts, CountNumbers, CountResults,
    MarkKernel = 32 * (int)CommandKind.Mark, MarkRows, MarkReads, MarkCounts, MarkMarks, MarkChanged, MarkSwept, MarkSweptRows, MarkUnspread, MarkLeft, MarkWaiting,
    LoopLimit = 32 * (int)CommandKind.Loop, LoopRounds, LoopBody,
    BreakCounts = 32 * (int)CommandKind.Break,
    CarryFrom = 32 * (int)CommandKind.Carry, CarryTo, CarryCountsFrom, CarryCountsTo,
    TallyTotal = 32 * (int)CommandKind.Tally, TallyRows,
    MustEqualExpected = 32 * (int)CommandKind.MustEqual, MustEqualActual, MustEqualProblem,
    WriteBytesRows = 32 * (int)CommandKind.WriteBytes, WriteBytesPieces, WriteBytesLength, WriteBytesFirst, WriteBytesSecond, WriteBytesThird, WriteBytesInput,
    WriteBytesSize, WriteBytesOutput,
    FlowKernel = 32 * (int)CommandKind.Flow, FlowReads, FlowCounts, FlowGiven, FlowControl, FlowTasks, FlowTaskWords, FlowFacts, FlowMade, FlowClosure,
    AdvanceKernel = 32 * (int)CommandKind.Advance, AdvanceReads, AdvanceCounts, AdvanceGiven, AdvanceUses, AdvanceParts, AdvanceRecordWords, AdvanceFacts, AdvanceMade, AdvanceClosure,
    LookupLeft = 32 * (int)CommandKind.Lookup, LookupWords, LookupRows, LookupStart, LookupMembers, LookupOrder, LookupValues, LookupIsAsked, LookupBeside,
    ComposeFromWords = 32 * (int)CommandKind.Compose, ComposeFrom, ComposeFromRows, ComposeToWords, ComposeTo, ComposeToRows, ComposeMade, ComposeWrites, ComposeFromAmount, ComposeToAmount, ComposeEach, ComposeIsFromSigned, ComposeIsToSigned,
    CloseBeforeRows = 32 * (int)CommandKind.Close, CloseClosure,

    // What there is that no command makes, or that is known by something else than the command that does. After these a label has the number of
    // a table, or 0.

    /// <summary>The count that is always one, and the one that is always zero.</summary>
    One = 32 * 1000, Never,

    /// <summary>In place of a column: the number of the row itself.</summary>
    RowNumber,

    /// <summary>The count of a table's rows.</summary>
    TableRows,

    /// <summary>A column of a table. The part is <see cref="Labels.PartOf"/> the number of the column.</summary>
    TableColumn,

    /// <summary>For facts read through the row that they are about: the place of the row's fact, or -1.</summary>
    TableIndex,

    /// <summary>The same for those that come in lists: where the facts about the row begin, and how many there are, or -1 for a set that is unknown.</summary>
    TableFirst, TableCount,

    /// <summary>For a fact of a repeat: the rows that are new, and the rows that new or changed facts are about.</summary>
    TableNew, TableChanged,

    /// <summary>For facts that state a nesting: how deep each is nested.</summary>
    TableNesting, TableNext,

    /// <summary>For sets with a limit: how many are unknown, and the columns of their keys.</summary>
    TableUnknownRows, TableUnknown,

    /// <summary>
    /// What a rule or a repeat has made of a fact: how many rows, and their columns, whose part is <see cref="Labels.PartOf"/> the number of the
    /// column. The number is 1024 times that of the table and which of all that makes the fact it is.
    /// </summary>
    PartRows, PartColumn,

    /// <summary>The count of the rows of a relation that are stored. The number is that of its node, and not of a table.</summary>
    RelationRows,

    /// <summary>A row count that several commands add to. It begins with zero, and the number is a place.</summary>
    Total,

    /// <summary>A column of the table that a repeat leaves. The number is that of the growing fact.</summary>
    Left,

    /// <summary>How many rows a rule of a repeat made, and in how many rounds it ran. The number is that of the rule's node.</summary>
    RuleRows, RuleRounds,

    /// <summary>A column of a variable of these rows. The part is <see cref="Labels.PartOf"/> the variable.</summary>
    RelationColumn,

    /// <summary>For facts that have a place for each row that they could be about: whether it has one, and the value or the word that orders it.</summary>
    PlaceIsThere, PlaceValue,

    /// <summary>A column of what one of those that make a fact has made, by a kernel that is there once for each of them. The number is that of the table.</summary>
    AtHandColumn,
}

/// <summary>
/// What a column or a row count is called. Mostly that is the command that makes it, and which of its arguments it is. A rule that knows what a
/// node of the plan needs so knows the names of all that is made for it.
/// </summary>
/// <param name="As">The parameter that it is given to in order to be made.</param>
/// <param name="Of">For what a command makes: its place, which is <see cref="Time.At"/>, or <see cref="Time.Inside"/> if it is in a loop.</param>
/// <param name="Part">For one of a list: its place there, which is above 0. Places need not follow each other.</param>
public readonly record struct Label(Parameter As, int Of, int Part);

static class Labels
{
    public static Label One() => new(Parameter.One, 0, 0);

    public static Label Never() => new(Parameter.Never, 0, 0);

    public static Label RowNumber() => new(Parameter.RowNumber, 0, 0);

    /// <summary>The count of the rows of a relation that something can go over.</summary>
    public static Label RowsOf(Ref<Node> relation) =>
        relation.Kind == NodeKind.Unit ? One()
        : relation.Kind == NodeKind.Scan && relation.Declared is { } table ? new(Parameter.TableRows, table.Number, 0) : new(Parameter.RelationRows, relation.Number, 0);

    /// <summary>The first column of a variable of the rows of a relation. The others have the next parts.</summary>
    public static Label VariableOf(Ref<Node> relation, Ref<Node> variable) => new(Parameter.RelationColumn, relation.Number, PartOf(variable.Operator, 0));

    /// <summary>The place in a list of a part of one of several things, such as a variable of some rows and one of the columns that its type needs.</summary>
    public static int PartOf(int number, int leaf) => number * 64 + leaf + 1;

    /// <summary>The same for a field of one of several records, or for the place in a list that is such a field.</summary>
    public static int InRecord(int item, int field, int place) => (item * 16 + field) * (1 << 14) + place;
}

/// <summary>When something happens in a run. What is less in the first of these that differs comes first.</summary>
/// <param name="Step">The step of the plan: 2 n + 1 for what the rules of step n need, and 2 n + 2 for the facts that it is the last to make. 0 is before all.</param>
/// <param name="At">
/// Its place there, or that of the loop that it is in. No two commands of a plan have the same one. It is <see cref="Times.Of"/> a node of the
/// plan, where what a node needs has lower numbers than it, or <see cref="Times.OfTable"/>.
/// </param>
/// <param name="Inside">0, or for what is in a loop its own place, which is like <paramref name="At"/> for others.</param>
public readonly record struct Time(int Step, int At, int Inside);

static class Times
{
    /// <summary>No node of a plan has as many commands.</summary>
    const int Most = 2048;

    /// <summary>The place of the first command for a node. What comes before all nodes has places below.</summary>
    const int FirstOfNodes = 1 << 26;

    /// <summary>The place of one of the commands for a node of the plan.</summary>
    /// <param name="node">The number of the node.</param>
    public static int Of(int node, int number) => FirstOfNodes + node * Most + number;

    /// <summary>The place of one of the commands for a growing fact that come before those for nodes, in the order of their phases.</summary>
    /// <param name="phase">Below 16.</param>
    /// <param name="fact">The number of the fact.</param>
    /// <param name="number">Below 16.</param>
    public static int BeforeNodes(int phase, int fact, int number) => (phase << 22) + (fact << 4) + number + 1;

    /// <summary>The same for commands of a repeat that come after those for nodes.</summary>
    /// <param name="phase">Below 32.</param>
    /// <param name="of">The number of a growing fact or a node.</param>
    /// <param name="number">Below 16.</param>
    public static int AfterNodes(int phase, int of, int number) => (1 << 30) + (1 << 29) + (phase << 24) + (of << 4) + number;

    /// <summary>The place of one of the commands that a table needs before anything else in a step.</summary>
    public static int BeforeNodes(int table, int number) => (1 << 25) + number * (1 << 18) + table;

    /// <summary>The place of one of the commands that finish a table. They come in the order of their numbers, for all tables of a step together.</summary>
    /// <param name="table">The number of the table.</param>
    public static int OfTable(int table, int number) => (1 << 30) + number * (1 << 19) + table;

    /// <summary>The place of something, or after it the end of the loop that it begins.</summary>
    public static long Turn(Time time) => ((long)time.At << 32) + time.Inside;

    public static long EndOfLoop(Time time) => ((long)time.At << 32) + int.MaxValue;
}

/// <summary>What an argument is.</summary>
public enum ArgumentKind
{
    /// <summary>A number that means itself.</summary>
    Number,

    /// <summary>The same with 64 bits.</summary>
    Long,

    True, False, Null,

    /// <summary>A text.</summary>
    Text,

    /// <summary>One of <see cref="Parallel.GrownCombine"/>.</summary>
    Combine,

    /// <summary>One of <see cref="Parallel.Rounds"/>. The commands of the loop follow it.</summary>
    Rounds,

    /// <summary>A list among several, which the arguments with the same item are in. Every one is stated, because it may be empty.</summary>
    List,

    /// <summary>A record among several, which the arguments with the same item are fields of.</summary>
    Record,

    /// <summary>The list that is the last argument, if the command has it.</summary>
    LastList,
}

/// <summary>A command that has a name, and its arguments that are lists. All others have one value.</summary>
[Table] public readonly partial record struct CommandForm(CommandKind Kind, Range<byte> Name, Range<ListOf> Lists);

[Table] public readonly partial record struct ListOf(Parameter As);

/// <summary>A command that C# makes.</summary>
/// <param name="Rule">The number of the rule that it is for, or -1.</param>
[Table] public readonly partial record struct GivenCommand(Time At, Ref<CommandForm> Do, int Rule);

/// <summary>An argument of a command, or one of the items if it is a list.</summary>
/// <param name="At">The time of the command.</param>
/// <param name="Item">Which list or record it is in or begins, if there are several.</param>
/// <param name="Field">Which field of a record it is or is in, from 1 on. 0 for what is not in a record.</param>
/// <param name="Place">The place in the innermost list that it is in, from 1 on. 0 for what is not in one.</param>
[Table] public readonly partial record struct GivenArgument(Time At, Parameter As, int Item, int Field, int Place, ArgumentKind Is, long Number, Range<byte> Text);
