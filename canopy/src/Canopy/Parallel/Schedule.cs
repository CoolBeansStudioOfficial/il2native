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

    /// <summary>
    /// The constant texts that rows write. On graphics cards they are after the input's bytes, from the next whole word on, and what
    /// writes them finds them there.
    /// </summary>
    public byte[] Texts { get; init; } = [];

    /// <summary>Where each column is used last, if only outputs are wanted at the end. Every run needs the same.</summary>
    internal Liveness Ends => field ??= new(this, keepsFacts: false, Commands);

    /// <summary>
    /// The columns of facts that only say of each row which it is, and whether any command reads them. They are not made if none does, and a graphics card
    /// does not send them to the host: whoever looks at a row knows its number.
    /// </summary>
    internal IReadOnlyDictionary<int, bool> Numbers => field ??= FindNumbers();

    Dictionary<int, bool> FindNumbers()
    {
        var facts = Facts.SelectMany(f => f.Columns.Select(c => (c, f.Rows))).ToLookup(f => f.c, f => f.Rows);
        var scattered = Commands.OfType<Scatter>().Where(s => s is { At: RowNumber, Value: RowNumber, Rest: null, IsWhole: true } && s.Rows == s.Places).Select(s => (By: (Command)s, s.Result, s.Rows));
        var along = Commands.OfType<Along>().SelectMany(a => a.Results.Where(r => r.IsNumbered).Select(r => (By: (Command)a, Result: r.Columns[0], r.Rows)));
        return scattered.Concat(along)
            .Where(s => facts[s.Result].Any() && facts[s.Result].All(rows => rows == s.Rows))
            .Where(s => Commands.Sum(c => Liveness.WrittenBy(c).Count(w => w == s.Result)) == 1)
            .ToDictionary(s => s.Result, s => Commands.Any(c => c != s.By && Liveness.ColumnsOf(c).Contains(s.Result)));
    }

    /// <summary>Where <see cref="Texts"/> begin after so many bytes of input.</summary>
    internal static int TextsAfter(int bytes) => (bytes + 3) / 4 * 4;

    /// <summary>How many bytes the input's column of bytes has with the texts.</summary>
    internal int BytesWithTexts(int bytes) => Texts.Length == 0 ? bytes : checked(TextsAfter(bytes) + Texts.Length);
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
    // What is no rule by itself has a space in its name, and makes no rows of its own.
    internal RuleCost Cost(long made, int rounds, TimeSpan time) => new(Name, Bytes >= 0 || Name.Contains(' ') ? 0 : made, rounds, time)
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
    /// <summary>
    /// The rule this belongs to, by position. Work that is for no rule, such as combining a fact's rows, has an entry of its own among
    /// the rules, with the name of its repeat or fact.
    /// </summary>
    public int Rule { get; init; } = -1;
}

/// <summary>In place of all commands: what the program needs that this back end does not have yet.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Unsupported(string What) : Command;

/// <summary>Computes columns row by row.</summary>
/// <param name="Scale">How many entries each row has in every column it writes.</param>
/// <param name="Counts">The row counts it looks at, besides its own.</param>
/// <param name="Scales">The same for each column it writes, if they differ.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Apply(int Kernel, int Rows, int Scale, int[] Reads, int[] Counts, int[] Writes, int[]? Scales = null) : Command
{
    internal int ScaleOf(int write) => Scales is null ? Scale : Scales[write];
}

/// <summary>Finds the rows whose flag is one, in order.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Keep(int Flags, int Rows, int Kept, int Index) : Command;

/// <summary>Gives each row as many rows as its count says, numbered from its start.</summary>
/// <param name="Places">
/// Where the rows of each begin among those made, with their number after the last. With it the owners and the rows are not stored, so that
/// they are -1: the one kernel that reads them finds them in this.
/// </param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Expand(int Start, int Count, int Rows, int Expanded, int Owner, int Row, int? Places = null) : Command;

/// <summary>Puts rows in the order of their words, first to last, each unsigned. Equal rows stay in order.</summary>
/// <param name="Turns">
/// For each word which bits are turned around in it before it is compared: the highest of a number with a sign, and all of them besides that where the largest comes first. Null if
/// there are none in any.
/// </param>
/// <param name="Halves">For each word whether it is a column of 32 bits (0), or the lower (1) or the upper half (2) of one of 64. Null if all are columns of 32 bits.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Sort(int[] Words, int Rows, int Order, int[]? Turns = null, int[]? Halves = null) : Command
{
    internal int[] TurnOfEach => Turns ?? new int[Words.Length];

    internal int[] HalfOfEach => Halves ?? new int[Words.Length];
}

/// <summary>
/// Finds where each group of sorted rows with equal words begins. The column of starts has one entry more than there
/// are groups: the number of rows.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Divide(int[] Words, int Order, int Rows, int Groups, int Start) : Command;

/// <summary>The row at the beginning, or the end, of each group.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Pick(int Order, int Start, int Groups, bool Last, int Row) : Command;

/// <summary>
/// The row of each group whose words come first, or last, in the order that <see cref="Sort"/> would give them. Of rows that are
/// equal it is the one with the lowest number, or the highest.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record PickBest(int[] Words, int Order, int Rows, int Start, int Groups, bool Last, int Row) : Command;

/// <summary>The 64-bit total of each group. It wraps.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record GroupTotal(int Value, int Order, int Rows, int Start, int Groups, int Total) : Command;

/// <summary>The 64-bit total of the rows before each row. It wraps.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record RunningTotal(int Amount, int Rows, int Before) : Command;

/// <summary>Copies the rows an index names.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Take(int Index, int Rows, int[] From, int[] To) : Command;

/// <summary>Puts the rows of several tables one after another.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Concat(int[] Rows, int[][] From, int Total, int[] To) : Command;

/// <summary>Writes each row's value where the row says. No two rows of one command name the same place.</summary>
/// <param name="At">The place of each row, or <see cref="Schedule.RowNumber"/>.</param>
/// <param name="Rest">What all other places get. Without it they keep what they have, unless the result is whole.</param>
/// <param name="IsWhole">Whether the rows name every place, so that the result is new and nothing has to be put into it first.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Scatter(int At, int Value, int Rows, int Places, int Result, int? Rest, bool? IsWhole = null) : Command;

/// <summary>
/// Gives each row the first row of its group. Rows that lead to each other along links are in one group.
/// </summary>
/// <param name="IsEitherWay">Whether each link leads both ways.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Collapse(int From, int To, int Links, int Rows, int Group, bool IsEitherWay = false) : Command;

/// <summary>Puts rows with equal keys together, on the CPU in their order. Rows whose key is not a place are left out.</summary>
/// <param name="Value">What is kept of each row, or <see cref="Schedule.RowNumber"/>.</param>
/// <param name="Start">Where the rows of each key begin, and after the last key where they end.</param>
/// <param name="InOrder">Whether the rows of each key must be in their order, which the CPU always does.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Gather(int Key, int Value, int Rows, int Places, int Start, int Members, bool? InOrder = null) : Command;

/// <summary>
/// On the CPU, puts rows with equal keys together, in their order, so that they can be found by the words of a key. The command chooses the
/// places. One or two numbers are places themselves if there are not many more in their range than rows. Otherwise the hash of a key says
/// its place, and its words are kept with each row.
/// </summary>
/// <param name="Left">A column that is below zero for each row that is left out, or -1 if none is.</param>
/// <param name="Start">Where the rows of each place begin, and after the last where they end.</param>
/// <param name="Members">The rows, with the words of their keys or without.</param>
/// <param name="Order">A column whose words the rows of each key are put in the order of, or null if they stay in their own.</param>
/// <param name="Values">Gets that word for each row, in the order of the members, if there is such a column.</param>
/// <param name="IsAsked">Whether it is only asked whether there are rows with a key, so that one of them is enough.</param>
/// <param name="Beside">The column whose value the members have in place of the number of each row, because no kernel needs anything else of the rows that it finds, or -1.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Lookup(int Left, int[] Words, int Rows, int Start, int Members, int? Order = null, int? Values = null, bool? IsAsked = null, int Beside = -1) : Command;

/// <summary>
/// Finds a closure as rows of bits before the rounds that would otherwise find it, if the numbers of rows call for that. Then it writes what
/// it found, in the order of the two columns, and what was found before counts as nothing, so that the rounds find nothing.
/// </summary>
/// <param name="BeforeRows">How many facts were found before, which the rounds would go on from.</param>
/// <param name="Closure">
/// As <see cref="Flow.Closure"/> says it: which column of a fact is kept and which moves, those columns of the facts that were found before, how
/// many links there are and where they begin and lead, whether the kept and the moving column are signed, how many facts are found, and their
/// two columns.
/// </param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Close(int BeforeRows, int[] Closure) : Command;

/// <summary>
/// Runs the general form as three kernels: maps of blocks of rows, what is carried to each block, and the results.
/// </summary>
/// <param name="Kernel">The first of the three.</param>
/// <param name="GroupRows">How many rows a workgroup takes.</param>
/// <param name="MapWords">How many words the map of a block has.</param>
/// <param name="StartWords">How many words say what is carried to a block.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Fold(int Kernel, int Rows, int[] Reads, int[] Counts, int GroupRows, int MapWords, int StartWords, FoldResult[] Results) : Command;

/// <summary>What one rule makes in <see cref="Fold"/>.</summary>
/// <param name="Counted">Which word of what is carried counts its rows, or -1 if the row count is known already.</param>
/// <param name="Flags">A column that says which rows have a result, or -1.</param>
/// <param name="Scale">How many entries each row has.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record FoldResult(int Rows, int[] Columns, int Counted, int Flags, int Scale);

/// <summary>
/// Joins rows by a key and gives each pair of what both sides say, but not the key. A pair that several keys lead to is there once, and the pairs come in
/// the order of what the first side says and then of the other, as numbers without a sign or with one.
/// </summary>
/// <param name="FromWords">The words of the keys of one side.</param>
/// <param name="From">What its rows say, which is the first of a pair.</param>
/// <param name="Writes">The two numbers of each pair, and a total if there is a third.</param>
/// <param name="FromAmount">What each row of one side adds to the total of each pair that it is in, times what the row of the other side says, or -1 if that is 1.</param>
/// <param name="Each">What both are multiplied by.</param>
/// <param name="IsFromSigned">Whether what one side says is in the order of numbers with a sign.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Compose(
    int[] FromWords, int From, int FromRows, int[] ToWords, int To, int ToRows, int Made, int[] Writes, int FromAmount = -1, int ToAmount = -1, int Each = 1,
    bool IsFromSigned = false, bool IsToSigned = false) : Command;

// Commands of the CPU back end's own division.

/// <summary>Runs a merged kernel: a whole chain of steps over rows, which makes any number of rows from each.</summary>
/// <param name="Made">The row count of what it makes.</param>
/// <param name="Into">
/// For rows that are facts which a repeat grows and takes at once, the number of that fact, or -1. Each row is looked for in the fact's table
/// while the kernel runs, and only one that is new or better is kept. The next merge gives these their rows, so nothing is written here.
/// </param>
/// <param name="Words">The kernel that makes the words of such rows, which the first merge of the fact ran, or -1.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Produce(int Kernel, int Rows, int[] Reads, int[] Counts, int Made, int[] Writes, int[] Changes, bool IsSet, int Into = -1, int Words = -1, int Folds = 0) : Command
{
    /// <summary>What a core may keep of the rows that have the same words in all columns but the last: their total, the smallest, the largest, or one of them where all columns are the same. The last two are for numbers without a sign.</summary>
    public const int Summed = 1, Smallest = 2, Largest = 3, Once = 4, SmallestUnsigned = 5, LargestUnsigned = 6;
}

/// <summary>
/// Runs the general form. What is carried along the rows is the same however the rows are divided, because doing one row
/// after another is associative.
/// </summary>
/// <param name="Measure">The kernel that only finds what rows do to what is carried, or -1 if nothing is.</param>
/// <param name="States">Every state that could be carried to a block of rows, each as the values it is made of.</param>
/// <param name="Totals">How many totals are carried after the state.</param>
/// <param name="Class">The column of bytes that a table finds the state from, or -1 if the kernel carries it itself.</param>
/// <param name="Before">The column for the state before each row, which is filled from that table before the kernel runs.</param>
/// <param name="Classify">The kernel that writes which class each row is of into <paramref name="Class"/>, or -1 if that is a column there is.</param>
/// <param name="After">The column for the state after each row, which is filled at the same time, or -1 if nothing reads it.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Along(int Kernel, int Measure, int Rows, int[] Reads, int[] Counts, long[][] States, int Totals, AlongResult[] Results, int[] Changes, int Class = -1, int Before = -1, int Classify = -1, int After = -1) : Command;

/// <summary>What one rule makes in <see cref="Along"/>.</summary>
/// <param name="Rows">The row count, or the number of bytes.</param>
/// <param name="Bytes">The column of the bytes it writes, or -1 if it makes rows.</param>
/// <param name="Every">If there is one fact for each row of a table, that table's row count. Each fact is put where its row is. Otherwise -1.</param>
/// <param name="IsNumbered">Whether the first of the columns only says of each row which it is, so that the kernel leaves it to whoever runs it.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record AlongResult(int Rows, int[] Columns, int Bytes, int Every, int Folds = 0, bool IsNumbered = false);

/// <summary>
/// Solves a tree from its roots down. From each row it climbs to the first one above that is solved, and solves everything
/// on the way back, so one core solves each row once however deep the tree is.
/// </summary>
/// <param name="Link">The parent of each row, or -1.</param>
/// <param name="Done">Whether each row is solved. A column of its own.</param>
/// <param name="Loops">The row count that is not zero if links form a loop.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Climb(int Kernel, int Rows, int[] Reads, int[] Counts, int Link, int Done, int[] Writes, int Loops) : Command;

/// <summary>
/// Solves a tree from its leaves up. Whoever solves the last child of a row goes on with that row, so cores never wait.
/// </summary>
/// <param name="Start">Where the children of each row begin among <paramref name="Members"/>, which are in the order of rows.</param>
/// <param name="Waits">How many children of each row are not solved yet. A column of its own.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Ascend(int Kernel, int Rows, int[] Reads, int[] Counts, int Link, int Start, int Members, int Waits, int[] Writes, int Loops) : Command;

/// <summary>
/// The same where the states of children may be combined in any order and grouping. Then nothing has to be put in order.
/// </summary>
/// <param name="Words">The state of the children of each row so far, and how many are not solved yet. A column of its own.</param>
/// <param name="Start">The number of the state of no children.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Rise(int Kernel, int Rows, int[] Reads, int[] Counts, int Link, int Words, int Start, int[] Writes, int Loops) : Command;

/// <summary>Marks every row on the chains of links that begin at some rows.</summary>
/// <param name="From">Whether each row is one of those.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Walk(int From, int Link, int Rows, int Marks, int Loops) : Command;

/// <summary>Runs a merged kernel that makes any number of rows from each, once it is known how many each makes.</summary>
/// <param name="Sizes">How many rows each row makes.</param>
/// <param name="Made">The row count of what it makes.</param>
/// <param name="FindsSizes">Whether it has a kernel before that one, which finds where the rows of each begin.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Emplace(int Kernel, int Rows, int[] Reads, int[] Counts, int Sizes, int Made, int[] Writes, bool FindsSizes) : Command;

/// <summary>
/// Makes rows findable by the words of a key. Each row leads to another one with the same hash. In a loop, only rows that
/// were added since the last round are looked at.
/// </summary>
/// <param name="Kernel">Computes the words.</param>
/// <param name="Heads">The first row of each list, or -1.</param>
/// <param name="Next">The row after each row, or -1.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Chain(int Kernel, int Rows, int[] Reads, int[] Counts, int[] Words, int Heads, int Next) : Command;

/// <summary>
/// Runs a merged kernel that makes at most one row from each, in one pass. Only where a block may wait for the one before it,
/// which WebGPU does not promise.
/// </summary>
/// <param name="Made">The row count of what it makes.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Compact(int Kernel, int Rows, int[] Reads, int[] Counts, int Made, int[] Writes) : Command;

// A fact that a repeat produces is a table that only gets longer.

/// <summary>How a growing fact decides between values.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public enum GrownCombine { None, Smallest, Largest, Only, Union }

/// <summary>
/// On the CPU, makes the finished table of facts that are each about a row, in the order of those rows. If they come in that
/// order already, and none is there twice, their columns are the table's.
/// </summary>
/// <param name="From">The columns of what rules gave, the row that each fact is about first.</param>
/// <param name="Words">What orders values, or the values themselves if there must be only one.</param>
/// <param name="KeyRows">The row count of the table that facts are about.</param>
/// <param name="Index">For each of its rows the place of its fact, or -1. Itself -1 if nobody asks.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Settle(int Rows, int[] From, int[] Words, GrownCombine Combine, int KeyRows, int Made, int[] To, int Index, string Problem) : Command;

/// <summary>Adds what is new among candidates to the table of a growing fact.</summary>
/// <param name="Fact">The number of the growing fact, by which <see cref="Cover"/> and kernels name it.</param>
/// <param name="KeyWords">How many of the words say what a fact is about. The others order its value, or are a set's member.</param>
/// <param name="KeyRows">The row count of the table whose rows the keys are, or -1 if keys are anything else.</param>
/// <param name="Words">The words of each candidate.</param>
/// <param name="From">The candidates' columns.</param>
/// <param name="Known">The table's columns, in the same order. For nested rows the last one is how deep they are.</param>
/// <param name="Index">For facts about a row: the place of the fact, or -1.</param>
/// <param name="First">For sets about a row: the member that was added last, or -1. <paramref name="Count"/> is how many there are, or less than zero if the set is unknown.</param>
/// <param name="Next">For sets about a row: the member that was added before each member, or -1.</param>
/// <param name="New">The rows that are new or have a better value.</param>
/// <param name="Changed">The rows they are about, once each, if keys are rows.</param>
/// <param name="Problem">What to say if there are two values where there must be one.</param>
/// <param name="TooDeep">What to say if a row is nested deeper than its fact states.</param>
/// <param name="Slots">On a graphics card: finds facts by the hash of their words, or -1.</param>
/// <param name="Held">On a graphics card: the words of each row, or -1 for words that are never compared.</param>
/// <param name="Stamps">On a graphics card: a mark for each row that sets are about.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Merge(
    int Fact, int KeyWords, int ValueWords, GrownCombine Combine, int Limit, int Nesting, int KeyRows, int Rows, int[] Words, int[] From, int KnownRows, int[] Known,
    int Index, int First, int Count, int Next, int NewRows, int New, int ChangedRows, int Changed, string Problem, string TooDeep,
    int Slots, int[] Held, int Stamps) : Command
{
    /// <summary>The columns that only one back end needs.</summary>
    internal IEnumerable<int> Own => [.. Held, Slots, Stamps];
}

/// <summary>Lets a growing fact have places for rows that were added to the table its keys refer to.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Cover(int Fact, int KeyRows, int[] Columns) : Command;

/// <summary>
/// Lets the next round be about the best of the facts that are new or still wait, where no value can lead to a better one.
/// </summary>
/// <param name="Facts">The numbers of all growing tables of the repeat.</param>
/// <param name="Lists">The columns that say which facts are new, and which rows they are about.</param>
/// <param name="Improving">The row count that is not zero if some value can lead to a better one after all.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Prefer(int[] Facts, bool IsLargest, int Improving, int[] Lists) : Command;

// Commands of the divisions for graphics cards.

/// <summary>Changes columns in place. Rows may see what others change meanwhile.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Update(int Kernel, int Rows, int[] Reads, int[] Counts, int[] Changes) : Command;

/// <summary>A row count if another one is not zero, and otherwise zero.</summary>
/// <param name="IfNone">Whether it is the other way round: the row count if the other one is zero.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Either(int Rows, int Condition, int Result, bool? IfNone = null) : Command;

// A fact that only says that something is so is one bit for each row.

/// <summary>Divides a row count, rounding up.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Quotient(int Rows, int By, int Result) : Command;

/// <summary>
/// Lets what became known in the last round spread to the rows that wait for it, and to no others. On a graphics card this
/// is one round, and work is shared out again among the members of each workgroup. On a processor it goes on until nothing
/// is new, because a core can go on with what it finds at once.
/// </summary>
/// <param name="Facts">The rows of each fact that something waits for.</param>
/// <param name="Marks">The columns of bits it changes in place.</param>
/// <param name="Times">How often it runs before looking whether anything was new. An even number.</param>
/// <param name="Links">
/// On a graphics card, what waits for one thing alone, between facts that others wait for. Along these a row can learn from one
/// far away.
/// </param>
/// <param name="Improving">
/// On a processor, the row count that is zero if no value leads to a better one, so that the best are gone on with first. Or -1
/// if that is not known.
/// </param>
/// <param name="Searches">
/// On a processor, for a fact that is searched for from many starts at once: how many rows the table of the starts' parameter has, or -1. Each
/// parameter's search is apart from the others, and goes over the rows as if it were the only one. The <see cref="Mark"/> before gives the starts.
/// </param>
/// <param name="Found">A row count that gets how many rows the searches have found.</param>
/// <param name="Parameters">The columns that get, for each of these rows, its parameter, its row and its value, in the order of parameter and row.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Push(
    int Kernel, int[] Facts, int[] Reads, int[] Counts, int[] Marks, int Changed, int News, int Rounds, int Times, SpreadFact[] Spreads, SpreadLink[] Links, int Improving,
    int Searches = -1, int Found = -1, int Parameters = -1, int Rows = -1, int Values = -1) : Command;

/// <summary>A fact while it spreads.</summary>
/// <param name="Words">The best value of each row so far, or -1 if it has none.</param>
/// <param name="Rows">How many rows could have it.</param>
/// <param name="Known">A bit for each row that has it.</param>
/// <param name="New">On a graphics card, a bit for each row that has it since the last round, or -1 if nothing waits for it.</param>
/// <param name="Later">Another column of such bits, for those that are gone on with later.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record SpreadFact(int Words, bool IsSmallest, int Rows, int Known, int New, int Later = -1);

/// <summary>Rows that have a fact as soon as others have one.</summary>
/// <param name="From">Which of the facts they wait for.</param>
/// <param name="Start">Where the links of each of its rows begin, or -1 if each has the one with its own number.</param>
/// <param name="Members">The rows they lead to.</param>
/// <param name="To">Which of the facts those rows get.</param>
/// <param name="Kernel">
/// If values spread: a kernel that writes the links, each with what it does to a value on its way. From them shortcuts are found if
/// there are long chains. Without values it is -1.
/// </param>
/// <param name="Rows">How many links that kernel writes.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record SpreadLink(int From, int Start, int Members, int To, int Kernel = -1, int Rows = 0);

/// <summary>Finds the rows whose bit is set, in order.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Unpack(int Bits, int Words, int Kept, int Index) : Command;

/// <summary>Counts, for each of several parts, the rows that its kernel finds something to be true of.</summary>
/// <param name="Rows">The rows of all parts together.</param>
/// <param name="Numbers">A column of its own for the numbers, one for each part.</param>
/// <param name="Results">The row counts that get them.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Count(int Kernel, int Rows, int[] Reads, int[] Counts, int Numbers, int[] Results) : Command;

/// <summary>Marks what is so before anything spreads, for the <see cref="Push"/> that follows.</summary>
/// <param name="Rows">The rows of all parts together.</param>
/// <param name="Marks">The columns of bits it changes in place.</param>
/// <param name="Changed">A column with one row, which the kernel of a graphics card sets if it marks something.</param>
/// <param name="Swept">
/// The bits of the fact, if the kernel also holds the rules that wait for it, so that running it again lets the fact spread further, or -1. A graphics
/// card may then go over the rows of all rules again and again instead of building the lists of those that wait, as far as that pays.
/// </param>
/// <param name="SweptRows">How many rows the fact could have.</param>
/// <param name="Unspread">The bits from which the <see cref="Push"/> begins. Nothing is left there if running the kernel again found all that there is.</param>
/// <param name="Left">A row count that gets zero in that case, so that the lists are not built, and something else if not.</param>
/// <param name="Waiting">
/// The rows of the rules that wait, which come after all others and are not among <paramref name="Rows"/>, or -1 if they are. A processor leaves them out where it builds the lists: once lists
/// are there, going over all rows before finds nothing that they would not.
/// </param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Mark(
    int Kernel, int Rows, int[] Reads, int[] Counts, int[] Marks, int Changed, int Swept = -1, int SweptRows = -1, int Unspread = -1, int Left = -1, int Waiting = -1) : Command;

/// <summary>
/// Makes all facts of a repeat at once, without rounds. A new fact is taken by whoever has nothing to do, and gives more. If a table turns out to
/// be too short, it gets longer and everybody goes on.
/// </summary>
/// <param name="Given">The row counts of what there is to begin with: first what other rules found of each fact, and then the rows of rules that wait for no fact.</param>
/// <param name="Control">A column in which the threads count.</param>
/// <param name="Tasks">How many tasks a block of threads has at most.</param>
/// <param name="TaskWords">How many words each of them has.</param>
/// <param name="Made">Where to put how many rows each of some rules has made.</param>
/// <param name="Closure">
/// If the only fact has two numbers and all that rules do is go on from one of them along links: which column stays the same and is the start, and which is the place, the
/// columns of starts and places that were found before, how many links there are, where they begin and lead, and whether starts and places are numbers with a
/// sign, 1 or 0. Then where all facts go if they are found as bits: how many, and their columns. They are in order, and there are none in the table then. Otherwise nothing.
/// </param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Flow(int Kernel, int[] Reads, int[] Counts, int[] Given, int Control, int Tasks, int TaskWords, FlowTable[] Facts, int[] Made, int[] Closure) : Command;

/// <summary>The table of a fact that a <see cref="Flow"/> or an <see cref="Advance"/> makes, and what finds its rows.</summary>
/// <param name="Rows">Where the number of rows goes.</param>
/// <param name="Candidates">How many rows others found.</param>
/// <param name="Columns">The columns that have an entry for each row.</param>
/// <param name="Ready">One that says which rows are written, or -1.</param>
/// <param name="Slots">What finds rows by a hash, or -1.</param>
/// <param name="Held">The columns that this hash is of.</param>
/// <param name="IsKeyed">Whether these have so few bits that they are what finds a row themselves.</param>
/// <param name="Indexes">What finds rows by other hashes: the first row of each list.</param>
/// <param name="Places">How many rows there are that it can be about, or -1.</param>
/// <param name="Firsts">What finds rows by those.</param>
/// <param name="Sizes">How many each of those has, or -1.</param>
/// <param name="Problem">What to say if there are two values for one fact, or null if it has none.</param>
/// <param name="TooDeep">What to say if rows are nested too deep, or null if they are not nested.</param>
/// <param name="Pending">If values improve and rules read them: a column that says which rows are listed, or -1.</param>
/// <param name="List">The rows that are new or better than they were when rules last read them, or -1.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record FlowTable(int Rows, int Candidates, int[] Columns, int Ready, int Slots, int[] Held, bool IsKeyed, int[] Indexes, int Places, int[] Firsts, int Sizes, string? Problem, string? TooDeep, int Pending, int List)
{
    internal IEnumerable<int> All => [.. Columns, Ready, Slots, .. Indexes, .. Firsts, Sizes, Pending, List];
}

/// <summary>
/// Makes all facts of a repeat round by round, with one kernel for each part that rules have, however many rules and facts there are. For a card on which
/// threads may not wait for each other.
/// </summary>
/// <param name="Kernel">The first of the kernels: one for each part of rules, one that gives new facts their rows, one that finds out which are new, and one
/// that makes what they are found by larger.</param>
/// <param name="Given">The same as for <see cref="Flow"/>.</param>
/// <param name="Uses">For each fact, and then for all that is there to begin with, what each row is for: how many rules read it.</param>
/// <param name="Parts">What rules do in each part.</param>
/// <param name="Closure">As <see cref="Flow.Closure"/> says it.</param>
/// <param name="RecordWords">How many words say all of a fact.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Advance(int Kernel, int[] Reads, int[] Counts, int[] Given, int[] Uses, AdvancePart[] Parts, int RecordWords, FlowTable[] Facts, int[] Made, int[] Closure) : Command;

/// <summary>What some part of all rules does.</summary>
/// <param name="HasFacts">Whether it gives facts.</param>
/// <param name="GoesOn">Whether it gives rows for the next part.</param>
/// <param name="HasLists">Whether some of those are found one after another.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record AdvancePart(bool HasFacts, bool GoesOn, bool HasLists);

/// <summary>What the rounds of a <see cref="Loop"/> are for.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public enum Rounds
{
    /// <summary>Each makes the facts that those of the round before allow.</summary>
    Waits,

    /// <summary>Each doubles a distance for the few rows that were picked to stand for all.</summary>
    Doublings,

    /// <summary>The same within one input table. Then the longest input says how many rounds are enough.</summary>
    DoublingsInInput,
}

/// <summary>
/// Runs commands again and again until a <see cref="Break"/> among them finds nothing to do. What they write is gone
/// after each round, except what a <see cref="Carry"/> hands on and what a <see cref="Scatter"/>,
/// an <see cref="Update"/> or a <see cref="Push"/> changes in place.
/// Loops are not nested.
/// </summary>
/// <param name="Limit">The most rounds, after which it ends all the same. Zero if only having nothing to do ends it.</param>
/// <param name="Rounds">What each round does.</param>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Loop(int Limit, Rounds Rounds, Command[] Body) : Command
{
    /// <summary>The columns that are written anew in each round.</summary>
    internal IReadOnlySet<int> Own { get; } = Body.Where(c => c is not (Carry or Update or Push or Cover or Chain or Scatter { Rest: null, IsWhole: null }))
        .SelectMany(c => c is Merge merge ? [merge.New, merge.Changed] : Liveness.WrittenBy(c)).Where(c => c >= 0).ToHashSet();

    /// <summary>What the CPU knows of each round. Every run needs the same.</summary>
    internal Cpu.CpuRound Round => field ??= new(this);
}

/// <summary>Ends a loop at once if all these row counts are zero.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Break(int[] Counts) : Command;

/// <summary>Gives columns and row counts of this round to the next, in place of what was there.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Carry(int[] From, int[] To, int[] CountsFrom, int[] CountsTo) : Command;

/// <summary>Adds a row count to a total.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record Tally(int Total, int Rows) : Command;

/// <summary>Stops the run as a defect if two row counts differ.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record MustEqual(int Expected, int Actual, string Problem) : Command;

/// <summary>
/// Writes bytes. Each row has a number of pieces. A piece is a length and up to 12 bytes in three words or, if the
/// last word is <see cref="IsRange"/>, a place among the input's bytes.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record WriteBytes(int Rows, int Pieces, int Length, int First, int Second, int Third, int Input, int Size, int Output) : Command
{
    public const uint IsRange = uint.MaxValue;
}
