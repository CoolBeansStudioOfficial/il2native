using System.ComponentModel;

namespace Canopy.Parallel;

/// <summary>
/// A pipeline as the commands of CANOPY.md section 5.1, one for each step of the plan. This is the unmerged division,
/// which every parallel back end can run. Columns, row counts and kernels are named by number. Column
/// <see cref="RowNumber"/> stands for the number of the row itself.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class Schedule
{
    public const int RowNumber = -1;

    /// <summary>The row count that is always one.</summary>
    public const int One = 0;

    /// <summary>
    /// How each column is stored: <c>n</c> for 32 bits a row, <c>w</c> for 64 bits, and <c>b</c> for bytes.
    /// </summary>
    public required string Columns { get; init; }

    /// <summary>How many row counts there are.</summary>
    public required int Counts { get; init; }

    public required IReadOnlyList<TablePlace> Inputs { get; init; }

    /// <summary>Every fact the pipeline produces, whether or not it is an output.</summary>
    public required IReadOnlyList<TablePlace> Facts { get; init; }

    public required IReadOnlyList<RulePlace> Rules { get; init; }

    public required IReadOnlyList<Command> Commands { get; init; }
}

/// <summary>Where a table is: its row count and its columns.</summary>
/// <param name="UnknownRows">For sets with a limit, how many are unknown, or zero if there is no such count.</param>
/// <param name="Unknown">The keys of the unknown sets.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record TablePlace(string Name, bool IsOutput, int Rows, int[] Columns, int UnknownRows, int[] Unknown);

/// <summary>A rule, and where the number of rows or bytes it produced is.</summary>
/// <param name="Bytes">The column of the bytes it wrote, or <see cref="Schedule.RowNumber"/> if it produces facts.</param>
/// <param name="Rounds">How many times it ran, as a row count.</param>
/// <param name="Width">How many bytes each of its rows takes.</param>
/// <param name="States">How many states its tree or sequence has.</param>
/// <param name="Operation">What it became part of.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record RulePlace(string Name, int Rows, int Bytes, int Rounds = Schedule.One, int Width = 0, int States = 1, string Operation = "")
{
    internal RuleCost Cost(long made, int rounds, TimeSpan time) => new(Name, Bytes >= 0 ? 0 : made, rounds, time)
    {
        States = States,
        Memory = Bytes >= 0 ? made : Math.Max(made, 0) * Width,
        Operation = Operation == "" ? Name : Operation,
    };
}

/// <summary>One command. Every column and row count is written by one command, except by <see cref="Scatter"/>.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract record Command
{
    /// <summary>The rule this belongs to, by position, or -1 for the work of combining facts.</summary>
    public int Rule { get; init; } = -1;
}

/// <summary>In place of all commands: what the program needs that this back end does not have yet.</summary>
public sealed record Unsupported(string What) : Command;

/// <summary>Computes columns row by row.</summary>
/// <param name="Scale">How many entries each row has in every column it writes.</param>
/// <param name="Counts">The row counts it looks at, besides its own.</param>
public sealed record Apply(int Kernel, int Rows, int Scale, int[] Reads, int[] Counts, int[] Writes) : Command;

/// <summary>Finds the rows whose flag is one, in order.</summary>
public sealed record Keep(int Flags, int Rows, int Kept, int Index) : Command;

/// <summary>Gives each row as many rows as its count says, numbered from its start.</summary>
public sealed record Expand(int Start, int Count, int Rows, int Expanded, int Owner, int Row) : Command;

/// <summary>Pairs all rows whose keys are equal, word by word.</summary>
public sealed record Match(int[] Left, int LeftRows, int[] Right, int RightRows, int Matched, int LeftIndex, int RightIndex) : Command;

/// <summary>Puts rows in the order of their words, first to last, each unsigned. Equal rows stay in order.</summary>
public sealed record Sort(int[] Words, int Rows, int Order) : Command;

/// <summary>
/// Finds where each group of sorted rows with equal words begins. The column of starts has one entry more than there
/// are groups: the number of rows.
/// </summary>
public sealed record Divide(int[] Words, int Order, int Rows, int Groups, int Start) : Command;

/// <summary>The row at the beginning, or the end, of each group.</summary>
public sealed record Pick(int Order, int Start, int Groups, bool Last, int Row) : Command;

/// <summary>The 64-bit total of each group. It wraps.</summary>
public sealed record GroupTotal(int Value, int Order, int Rows, int Start, int Groups, int Total) : Command;

/// <summary>The 64-bit total of the rows before each row. It wraps.</summary>
public sealed record RunningTotal(int Amount, int Rows, int Before) : Command;

/// <summary>Copies the rows an index names.</summary>
public sealed record Take(int Index, int Rows, int[] From, int[] To) : Command;

/// <summary>Puts the rows of several tables one after another.</summary>
public sealed record Concat(int[] Rows, int[][] From, int Total, int[] To) : Command;

/// <summary>Writes each row's value where the row says. No two rows of one command name the same place.</summary>
/// <param name="At">The place of each row, or <see cref="Schedule.RowNumber"/>.</param>
/// <param name="Rest">What all other places get. Without it they keep what they have.</param>
public sealed record Scatter(int At, int Value, int Rows, int Places, int Result, int? Rest) : Command;

/// <summary>
/// Writes each row's number where the row says, and leaves all other places. Of rows that name the same place any one
/// stays, so nothing but the choice among equal rows may depend on it.
/// </summary>
public sealed record Claim(int At, int Rows, int Result) : Command;

/// <summary>
/// Gives each row the first row of its group. Rows that lead to each other along links are in one group. Only the CPU back
/// end has this command so far.
/// </summary>
public sealed record Collapse(int From, int To, int Links, int Rows, int Group) : Command;

/// <summary>Puts rows with equal keys together. Rows whose key is not a place are left out.</summary>
/// <param name="Value">What is kept of each row, or <see cref="Schedule.RowNumber"/>.</param>
/// <param name="Start">Where the rows of each key begin, and after the last key where they end.</param>
/// <param name="IsOrdered">Whether rows with one key stay in order. Otherwise they may be in any.</param>
public sealed record Gather(int Key, int Value, int Rows, int Places, int Start, int Members, bool IsOrdered = false) : Command;

/// <summary>
/// Runs the general form as three kernels: maps of blocks of rows, what is carried to each block, and the results.
/// </summary>
/// <param name="Kernel">The first of the three.</param>
/// <param name="GroupRows">How many rows a workgroup takes.</param>
/// <param name="MapWords">How many words the map of a block has.</param>
/// <param name="StartWords">How many words say what is carried to a block.</param>
public sealed record Fold(int Kernel, int Rows, int[] Reads, int[] Counts, int GroupRows, int MapWords, int StartWords, FoldResult[] Results) : Command;

/// <summary>What one rule makes in <see cref="Fold"/>.</summary>
/// <param name="Counted">Which word of what is carried counts its rows, or -1 if the row count is known already.</param>
/// <param name="Flags">A column that says which rows have a result, or -1.</param>
/// <param name="Scale">How many entries each row has.</param>
public sealed record FoldResult(int Rows, int[] Columns, int Counted, int Flags, int Scale);

// Commands of the CPU back end's own division.

/// <summary>Runs a merged kernel: a whole chain of steps over rows, which makes any number of rows from each.</summary>
/// <param name="Made">The row count of what it makes.</param>
public sealed record Produce(int Kernel, int Rows, int[] Reads, int[] Counts, int Made, int[] Writes) : Command;

/// <summary>
/// Runs the general form. What is carried along the rows is the same however the rows are divided, because doing one row
/// after another is associative.
/// </summary>
/// <param name="Measure">The kernel that only finds what rows do to what is carried, or -1 if nothing is.</param>
/// <param name="States">Every state that could be carried to a block of rows, each as the values it is made of.</param>
/// <param name="Totals">How many totals are carried after the state.</param>
public sealed record Along(int Kernel, int Measure, int Rows, int[] Reads, int[] Counts, long[][] States, int Totals, AlongResult[] Results) : Command;

/// <summary>What one rule makes in <see cref="Along"/>.</summary>
/// <param name="Rows">The row count, or the number of bytes.</param>
/// <param name="Bytes">The column of the bytes it writes, or -1 if it makes rows.</param>
/// <param name="Every">If there is one fact for each row of a table, that table's row count. Each fact is put where its row is. Otherwise -1.</param>
public sealed record AlongResult(int Rows, int[] Columns, int Bytes, int Every);

/// <summary>
/// Solves a tree from its roots down. From each row it climbs to the first one above that is solved, and solves everything
/// on the way back, so each row is solved once however deep the tree is. One core finishes what lies under very long
/// chains, because several would all do the same work there.
/// </summary>
/// <param name="Link">The parent of each row, or -1.</param>
/// <param name="Done">Whether each row is solved. A column of its own.</param>
/// <param name="Loops">The row count that is not zero if links form a loop.</param>
public sealed record Climb(int Kernel, int Rows, int[] Reads, int[] Counts, int Link, int Done, int[] Writes, int Loops) : Command;

/// <summary>
/// Solves a tree from its leaves up. The rows are put in an order that has parents first, and solved from its end. Rows
/// that are equally deep are divided among cores.
/// </summary>
/// <param name="Start">Where the children of each row begin among <paramref name="Members"/>, which are in the order of rows.</param>
/// <param name="Order">A column of its own.</param>
public sealed record Descend(int Kernel, int Rows, int[] Reads, int[] Counts, int Link, int Start, int Members, int Order, int[] Writes, int Loops) : Command;

/// <summary>Marks every row on the chains of links that begin at some rows.</summary>
/// <param name="From">Whether each row is one of those.</param>
public sealed record Walk(int From, int Link, int Rows, int Marks, int Loops) : Command;

/// <summary>Runs a merged kernel that makes any number of rows from each, once it is known how many each makes.</summary>
/// <param name="Sizes">How many rows each row makes.</param>
/// <param name="Made">The row count of what it makes.</param>
public sealed record Emplace(int Kernel, int Rows, int[] Reads, int[] Counts, int Sizes, int Made, int[] Writes) : Command;

/// <summary>
/// Makes rows findable by the words of a key. Each row leads to another one with the same hash. In a loop, only rows that
/// were added since the last round are looked at.
/// </summary>
/// <param name="Kernel">Computes the words.</param>
/// <param name="Heads">The first row of each list, or -1.</param>
/// <param name="Next">The row after each row, or -1.</param>
public sealed record Chain(int Kernel, int Rows, int[] Reads, int[] Counts, int[] Words, int Heads, int Next) : Command;

// A fact that a repeat produces is a table that only gets longer.

/// <summary>How a growing fact decides between values.</summary>
public enum GrownCombine { None, Smallest, Largest, Only, Union }

/// <summary>Adds what is new among candidates to the table of a growing fact.</summary>
/// <param name="Fact">The number of the growing fact, by which <see cref="Cover"/> and kernels name it.</param>
/// <param name="KeyWords">How many of the words say what a fact is about. The others order its value, or are a set's member.</param>
/// <param name="KeyRows">The row count of the table whose rows the keys are, or -1 if keys are anything else.</param>
/// <param name="Words">The words of each candidate.</param>
/// <param name="From">The candidates' columns.</param>
/// <param name="Known">The table's columns, in the same order. For nested rows the last one is how deep they are.</param>
/// <param name="Index">For facts about a row: the place of the fact, or -1.</param>
/// <param name="First">For sets about a row: where its members begin in <paramref name="Members"/>. <paramref name="Count"/> is how many there are, or -1.</param>
/// <param name="MemberAt">Where the member is among the columns.</param>
/// <param name="Owners">For each place among the members, the row whose set they are.</param>
/// <param name="New">The rows that are new or have a better value.</param>
/// <param name="Changed">The rows they are about, once each, if keys are rows.</param>
/// <param name="Problem">What to say if there are two values where there must be one.</param>
/// <param name="TooDeep">What to say if a row is nested deeper than its fact states.</param>
/// <param name="Slots">On a graphics card: finds facts by the hash of their words, or -1.</param>
/// <param name="Held">On a graphics card: the words of each row, or -1 for words that are never compared.</param>
/// <param name="Next">On a graphics card: the member after each member of a set, or -1. Then <paramref name="First"/> is the first.</param>
/// <param name="Stamps">On a graphics card: a mark for each row that sets are about.</param>
public sealed record Merge(
    int Fact, int KeyWords, int ValueWords, GrownCombine Combine, int Limit, int Nesting, int KeyRows, int Rows, int[] Words, int[] From, int KnownRows, int[] Known,
    int Index, int First, int Count, int MemberAt, int[] Members, int Owners, int NewRows, int New, int ChangedRows, int Changed, string Problem, string TooDeep,
    int Slots = -1, int[]? Held = null, int Next = -1, int Stamps = -1) : Command
{
    /// <summary>The columns that only one back end needs.</summary>
    internal IEnumerable<int> Own => [.. Held ?? [], Slots, Next, Stamps];
}

/// <summary>Lets a growing fact have places for rows that were added to the table its keys refer to.</summary>
public sealed record Cover(int Fact, int KeyRows, int[] Columns) : Command;

// Commands of the WebGPU back end's own division. A fact that only says that something is so is one bit for each row.

/// <summary>Divides a row count, rounding up.</summary>
public sealed record Quotient(int Rows, int By, int Result) : Command;

/// <summary>
/// Lets what became known in the last round spread to the rows that wait for it, and to no others. Work is shared out
/// again among the members of each workgroup.
/// </summary>
/// <param name="Facts">The rows of each fact that something waits for.</param>
/// <param name="Marks">The columns of bits it changes in place.</param>
/// <param name="Times">How often it runs before looking whether anything was new. An even number.</param>
public sealed record Push(int Kernel, int[] Facts, int[] Reads, int[] Counts, int[] Marks, int Changed, int News, int Rounds, int Times) : Command;

/// <summary>Finds the rows whose bit is set, in order.</summary>
public sealed record Unpack(int Bits, int Words, int Kept, int Index) : Command;

/// <summary>Counts, for each of several parts, the rows that its kernel finds something to be true of.</summary>
/// <param name="Rows">The rows of all parts together.</param>
/// <param name="Numbers">A column of its own for the numbers, one for each part.</param>
/// <param name="Results">The row counts that get them.</param>
public sealed record Count(int Kernel, int Rows, int[] Reads, int[] Counts, int Numbers, int[] Results) : Command;

/// <summary>
/// Lets everything that is known spread at once. Its kernel goes over all rows of several rules and marks what follows
/// in place, so rows may already see what others mark at the same time. What is marked is never taken back.
/// </summary>
/// <param name="Rows">The rows of all its rules together.</param>
/// <param name="Marks">The columns it changes in place.</param>
/// <param name="Changed">A column with one row, which is zero before and after. The kernel sets it if it marks something new.</param>
/// <param name="News">The row count that says afterwards whether something new was marked.</param>
/// <param name="Rounds">The total to which it adds how often it went over the rows.</param>
/// <param name="Times">How often a device may go over the rows if looking for news in between takes longer.</param>
public sealed record Sweep(int Kernel, int Rows, int[] Reads, int[] Counts, int[] Marks, int Changed, int News, int Rounds, int Times) : Command;

/// <summary>
/// Runs commands again and again until a <see cref="Break"/> among them finds nothing to do. What they write is gone
/// after each round, except what a <see cref="Carry"/> hands on and what a <see cref="Scatter"/>, a <see cref="Claim"/>
/// or a <see cref="Sweep"/> changes in place.
/// Loops are not nested.
/// </summary>
/// <param name="Limit">The most rounds, after which it ends all the same. Zero if only having nothing to do ends it.</param>
/// <param name="IsInInput">
/// Whether each round doubles a distance within one input table. Then the longest input says how many rounds are enough.
/// </param>
public sealed record Loop(int Limit, bool IsInInput, Command[] Body) : Command
{
    /// <summary>The columns that are written anew in each round.</summary>
    internal IReadOnlySet<int> Own { get; } = Body.Where(c => c is not (Carry or Claim or Sweep or Push or Cover or Chain or Scatter { Rest: null }))
        .SelectMany(c => c is Merge merge ? [merge.New, merge.Changed] : Liveness.WrittenBy(c)).Where(c => c >= 0).ToHashSet();
}

/// <summary>Ends a loop at once if all these row counts are zero.</summary>
public sealed record Break(int[] Counts) : Command;

/// <summary>Gives columns and row counts of this round to the next, in place of what was there.</summary>
public sealed record Carry(int[] From, int[] To, int[] CountsFrom, int[] CountsTo) : Command;

/// <summary>Adds a row count to a total.</summary>
public sealed record Tally(int Total, int Rows) : Command;

/// <summary>Stops the run as a defect if two row counts differ.</summary>
public sealed record MustEqual(int Expected, int Actual, string Problem) : Command;

/// <summary>
/// Writes bytes. Each row has a number of pieces. A piece is a length and up to 12 bytes in three words or, if the
/// last word is <see cref="IsRange"/>, a place among the input's bytes.
/// </summary>
public sealed record WriteBytes(int Rows, int Pieces, int Length, int First, int Second, int Third, int Input, int Size, int Output) : Command
{
    public const uint IsRange = uint.MaxValue;
}
