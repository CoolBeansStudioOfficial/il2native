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
    WriteBytes,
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
    ExpandStart = 32 * (int)CommandKind.Expand, ExpandCount, ExpandRows, ExpandExpanded, ExpandOwner, ExpandRow,
    SortWords = 32 * (int)CommandKind.Sort, SortRows, SortOrder,
    DivideWords = 32 * (int)CommandKind.Divide, DivideOrder, DivideRows, DivideGroups, DivideStart,
    PickOrder = 32 * (int)CommandKind.Pick, PickStart, PickGroups, PickLast, PickRow,
    PickBestWords = 32 * (int)CommandKind.PickBest, PickBestOrder, PickBestRows, PickBestStart, PickBestGroups, PickBestLast, PickBestRow,
    GroupTotalValue = 32 * (int)CommandKind.GroupTotal, GroupTotalOrder, GroupTotalRows, GroupTotalStart, GroupTotalGroups, GroupTotalTotal,
    RunningTotalAmount = 32 * (int)CommandKind.RunningTotal, RunningTotalRows, RunningTotalBefore,
    TakeIndex = 32 * (int)CommandKind.Take, TakeRows, TakeFrom, TakeTo,
    ConcatRows = 32 * (int)CommandKind.Concat, ConcatFrom, ConcatTotal, ConcatTo,
    ScatterAt = 32 * (int)CommandKind.Scatter, ScatterValue, ScatterRows, ScatterPlaces, ScatterResult, ScatterRest,
    CollapseFrom = 32 * (int)CommandKind.Collapse, CollapseTo, CollapseLinks, CollapseRows, CollapseGroup, CollapseIsEitherWay,
    GatherKey = 32 * (int)CommandKind.Gather, GatherValue, GatherRows, GatherPlaces, GatherStart, GatherMembers, GatherWords,
    FoldKernel = 32 * (int)CommandKind.Fold, FoldRows, FoldReads, FoldCounts, FoldGroupRows, FoldMapWords, FoldStartWords, FoldResults,
    ProduceKernel = 32 * (int)CommandKind.Produce, ProduceRows, ProduceReads, ProduceCounts, ProduceMade, ProduceWrites, ProduceChanges, ProduceIsSet,
    AlongKernel = 32 * (int)CommandKind.Along, AlongMeasure, AlongRows, AlongReads, AlongCounts, AlongStates, AlongTotals, AlongResults, AlongChanges,
    ClimbKernel = 32 * (int)CommandKind.Climb, ClimbRows, ClimbReads, ClimbCounts, ClimbLink, ClimbDone, ClimbWrites, ClimbLoops, ClimbLeft,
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
    EitherRows = 32 * (int)CommandKind.Either, EitherCondition, EitherResult,
    QuotientRows = 32 * (int)CommandKind.Quotient, QuotientBy, QuotientResult,
    PushKernel = 32 * (int)CommandKind.Push, PushFacts, PushReads, PushCounts, PushMarks, PushChanged, PushNews, PushRounds, PushTimes, PushSpreads, PushLinks, PushImproving,
    UnpackBits = 32 * (int)CommandKind.Unpack, UnpackWords, UnpackKept, UnpackIndex,
    CountKernel = 32 * (int)CommandKind.Count, CountRows, CountReads, CountCounts, CountNumbers, CountResults,
    MarkKernel = 32 * (int)CommandKind.Mark, MarkRows, MarkReads, MarkCounts, MarkMarks, MarkChanged,
    LoopLimit = 32 * (int)CommandKind.Loop, LoopRounds, LoopBody,
    BreakCounts = 32 * (int)CommandKind.Break,
    CarryFrom = 32 * (int)CommandKind.Carry, CarryTo, CarryCountsFrom, CarryCountsTo,
    TallyTotal = 32 * (int)CommandKind.Tally, TallyRows,
    MustEqualExpected = 32 * (int)CommandKind.MustEqual, MustEqualActual, MustEqualProblem,
    WriteBytesRows = 32 * (int)CommandKind.WriteBytes, WriteBytesPieces, WriteBytesLength, WriteBytesFirst, WriteBytesSecond, WriteBytesThird, WriteBytesInput,
    WriteBytesSize, WriteBytesOutput,
}

/// <summary>When something happens in a run. What is less in the first of these that differs comes first.</summary>
/// <param name="Step">The step of the plan: 2 n + 1 for what the rules of step n need, and 2 n + 2 for the facts that it is the last to make. 0 is before all.</param>
/// <param name="At">Its place there. For rules that is <see cref="Times.Of"/> a node of the plan, because what a node needs has lower numbers than it.</param>
/// <param name="Inside">0, or for what is in a loop its place there. The loop itself has the same time but for this.</param>
public readonly record struct Time(int Step, int At, int Inside);

static class Times
{
    /// <summary>No node of a plan has as many commands.</summary>
    const int Most = 256;

    /// <summary>The place of one of the commands for a node of the plan.</summary>
    /// <param name="node">The number of the node.</param>
    public static int Of(int node, int number) => node * Most + number;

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
