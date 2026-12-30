using Canopy.Parallel;

namespace Canopy.WebGpu;

/// <summary>One kernel of a submission.</summary>
/// <param name="Kernel">A kernel of the pipeline by number, or -1 for one of <see cref="GpuCommands"/>.</param>
/// <param name="Command">The text of the command's kernel.</param>
/// <param name="Script">Where its part of the script begins, in words.</param>
/// <param name="Work">Which arguments say how much it does, or -1 for <see cref="GpuCommands.Prepare"/>, which runs once.</param>
/// <param name="Rule">The rule it belongs to, or -1.</param>
/// <param name="IsPart">Whether it is one of the parts a kernel is run in, which each go to the card in a submission of their own.</param>
/// <param name="IsSaying">Whether it is a kernel of the program that binds what workgroups say.</param>
sealed record GpuStep(int Kernel, string? Command, int Script, int Work, int Rule, bool IsPart = false, bool IsSaying = false);

/// <summary>An output in the order in which outputs are published.</summary>
/// <param name="Slot">Where in the state its place is.</param>
/// <param name="Rows">Where in the state its row count is.</param>
sealed record GpuOutput(int Column, int Slot, int Rows, int WordsPerRow, bool IsNumbers = false);

/// <summary>
/// A schedule as the kernels of one submission. What each does depends only on the schedule and on the device's
/// limits. How much each does is found on the device.
/// </summary>
sealed class GpuRecording
{
    enum Step { End, Work, Release, Scale, Add, Divide, Read, Place, MustEqual, Publish, Move, Break, EndLoop, Hear, Exchange, Digit, Only, Lengthen, Adopt, Renew, Subtract, If, IfNot, Leap, Skip, Double, PlaceIfAllowed, IfAtMost, Part, Cut, IsOdd, PlaceForNow, IfShort, Fit, Batch, MustBeIdle, StopAll }

    readonly Schedule schedule;
    readonly int alignment;
    readonly int merges;
    readonly List<uint> script = [];
    readonly List<GpuStep> steps = [];
    readonly List<GpuOutput> outputs = [];
    readonly List<string> promises = [];
    readonly long room;
    readonly IReadOnlyList<int> rounds;
    readonly int mostRounds;
    readonly int doublings;
    readonly int digitsFrom, parts;
    readonly GpuBounds bounds;
    readonly GpuCommands.Digits digits;
    readonly int atOnceFrom;
    readonly int sortsBucketsFrom;
    readonly IReadOnlyList<string> kernels;

    // The preparation being written, the kernels that wait for it, and the places that are free after them.
    readonly List<uint> preparation = [];
    readonly List<GpuStep> waiting = [];
    readonly List<int> finished = [];
    int counts;
    int slots;

    /// <summary>What may have a place, and the most that ever may. In a loop everything that one of its rounds places counts for all of them.</summary>
    readonly HashSet<int> placed = [], placedInLoop = [];
    int mostPlaced;
    bool isInLoop;
    int rule = -1;

    /// <summary>For each grouping, where the state says how many of its rows went by the table.</summary>
    public List<int> ByTable { get; } = [];

    /// <param name="alignment">What the start of each part of the script must be a multiple of, in words.</param>
    /// <param name="room">The most words the heap can have, which bounds how many rows there can be to sort.</param>
    /// <param name="rounds">How many rounds are recorded of each loop whose number of rounds is not known from the start, in their order. There may be fewer than loops.</param>
    /// <param name="mostRounds">The same for those that nothing is known of yet.</param>
    /// <param name="bounds">From how many rows on it goes which way.</param>
    /// <param name="digits">What sorts by digits on this device.</param>
    /// <param name="doublings">How many rounds a loop needs that doubles a distance until it is as long as the longest input.</param>
    public GpuRecording(Schedule schedule, IReadOnlyList<string> kernels, bool capture, int alignment, long room, IReadOnlyList<int> rounds, int mostRounds, int doublings, GpuBounds bounds, GpuCommands.Digits digits, int parts = 1, IReadOnlyCollection<int>? idle = null, bool isSlow = false, bool isLarge = false)
    {
        this.bounds = bounds;
        (this.schedule, this.alignment, this.room, this.rounds, this.mostRounds, this.doublings, this.digitsFrom, this.digits, this.parts) = (schedule, alignment, room, rounds, mostRounds, doublings, bounds.DigitsFrom, digits, parts);
        if (!digits.IsSwept && digitsFrom > 0) digitsFrom = Math.Max(digitsFrom, DigitsFromInSeveralPasses);
        this.idle = idle is null ? null : [.. idle];
        (this.isSlow, this.isLarge, groupsInBatch) = (isSlow, isLarge, isSlow ? 4096 : 32768);
        this.atOnceFrom = bounds.AtOnceFrom;
        this.sortsBucketsFrom = bounds.SortsBucketsFrom;
        this.kernels = kernels;

        (Allowed, ResultRoom) = (NewCount(), NewCount());
        placed.UnionWith(schedule.Inputs.SelectMany(t => t.Columns).Select(Slot));

        // Sorting rows takes two words for each, and there is at least one word to sort by.
        while ((long)GpuCommands.RowsInRun << merges < room / 3) merges++;

        var levels = Levels.Of(Skip.FoundIn(1L << doublings > bounds.HashRows ? Grouping.FoundIn(schedule.Commands) : schedule.Commands, schedule.Inputs.Select(t => t.Rows)));
        Record(levels, new Liveness(schedule, capture, [.. levels.SelectMany(l => l)]));

        rule = -1;
        foreach (var table in schedule.Facts.Where(f => f.IsOutput || capture))
        {
            outputs.AddRange(table.Columns.Select(c => new GpuOutput(c, Slot(c), Rows(table.Rows), WordsPerRow(c), schedule.Numbers.ContainsKey(c))));
            outputs.AddRange(table.Unknown.Select(c => new GpuOutput(c, Slot(c), Rows(table.UnknownRows), WordsPerRow(c))));
        }

        foreach (var written in schedule.Rules.Where(r => r.Bytes >= 0))
        {
            var words = NewCount();
            Add(Step.Divide, words, Rows(written.Rows), 4);
            outputs.Add(new(written.Bytes, Slot(written.Bytes), words, 1));
        }

        PublishOutputs();
        Flush();
        var prepare = GpuCommands.PrepareFor(Math.Max(mostPlaced, placed.Count));
        for (var i = 0; i < steps.Count; i++)
            if (steps[i].Work < 0) steps[i] = steps[i] with { Command = prepare };

        // Every kernel sees as much of the script as the one that needs the most.
        script.AddRange(new uint[PartSize]);

        // Counts and places that only commands need come after those that the generated kernels know.
        PlacesStart = TemporaryCounts + counts;
        StateSize = PlacesStart + GpuState.WordsPerPlace * (schedule.Columns.Length + slots) + GpuState.AfterPlaces;
    }

    // The temporary places come before the temporary counts, and there is room for every one a pipeline can need.
    const int MostTemporarySlots = 1024;

    /// <summary>How many rows of a fact one workgroup of <see cref="Push"/> looks at. The generator's <c>WgslKernels</c> has the same number.</summary>
    const int RowsInPush = 512;

    /// <summary>
    /// How many parts of rows that many wait for a list of a <see cref="Push"/> holds, and how many workgroups more than the facts need
    /// take them.
    /// </summary>
    const int HubEntries = 1 << 15, HubGroups = 64;

    /// <summary>The two lists of each push of the loop that is being recorded, which its kernels fill and empty in turn.</summary>
    readonly Dictionary<Push, (int First, int Second, int Groups)> hubs = [];

    int FirstSlot => GpuState.FirstCount + schedule.Counts;

    // An even number of places after the first column's, so that they are numbered as columns are.
    int TemporarySlots => FirstSlot + 2 * Math.Max(schedule.Columns.Length, (bounds.SlotsFrom - FirstSlot + 1) / 2);

    int TemporaryCounts => TemporarySlots + 2 * MostTemporarySlots;

    public uint[] Script => [.. script];

    public IReadOnlyList<GpuStep> Steps => steps;

    public IReadOnlyList<GpuOutput> Outputs => outputs;

    /// <summary>What to say about each promise that may be broken.</summary>
    public IReadOnlyList<string> Promises => promises;

    /// <summary>The most words that one kernel needs of the script.</summary>
    public int PartSize { get; private set; }

    /// <summary>Where the state's list of used places begins.</summary>
    public int PlacesStart { get; }

    /// <summary>Where the state says how many words the host allows.</summary>
    public int Allowed { get; }

    /// <summary>Where the state says how many words of outputs can be read back.</summary>
    public int ResultRoom { get; }

    public int StateSize { get; }

    /// <summary>How many kernels have an amount of work.</summary>
    public int Works { get; private set; }

    /// <summary>Where in the state the place and the size of a column are.</summary>
    public int Slot(int column) => FirstSlot + 2 * column;

    public static int Rows(int count) => GpuState.FirstCount + count;

    int WordsPerRow(int column) => schedule.Columns[column] == 'w' ? 2 : 1;

    int NewCount() => TemporaryCounts + counts++;

    readonly Stack<int> freeSlots = [];

    /// <summary>A place for something that only this command needs.</summary>
    int NewSlot()
    {
        if (freeSlots.TryPop(out var free)) return free;
        if (slots == MostTemporarySlots) throw new InvalidOperationException("A command needs too many places.");
        return TemporarySlots + 2 * slots++;
    }

    void Add(Step step, int a, int b = 0, int c = 0, int d = 0, int e = 0) =>
        preparation.AddRange([(uint)step, (uint)a, (uint)b, (uint)c, (uint)d, (uint)e]);

    /// <summary>Gives a place to rows of so many words, and to some words more.</summary>
    void Place(int slot, int rows, int words = 1, int more = 0) => Add(Step.Place, slot, rows, words, more);

    void PlaceColumn(int column, int rows, int more = 0) => Place(Slot(column), rows, WordsPerRow(column), more);

    int Scaled(int count, int by, int more = 0)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(by, 1 << 16);
        var result = NewCount();
        Add(Step.Scale, result, count, by, more);
        return result;
    }

    /// <summary>Adds a kernel that starts once all that is being prepared is ready.</summary>
    /// <param name="rows">Where the state says how many rows there are.</param>
    /// <param name="group">How many of them one workgroup handles.</param>
    /// <param name="above">There is nothing to do unless there are more rows than this.</param>
    /// <param name="least">The fewest workgroups there are otherwise.</param>
    void Run(string? command, int rows, int[] numbers, int kernel = -1, int group = 64, int above = 0, int least = 0, bool isSaying = false)
    {
        if (command is not null) arguments.Check(command, numbers.Length);
        if (!isInLoop) steady.Add(Works);
        Add(Step.Work, Works, rows, group, above, least);
        waiting.Add(new(kernel, command, Write(numbers.Select(n => (uint)n)), Works++, rule, IsSaying: isSaying));
    }

    /// <summary>
    /// Runs a kernel that has a thread for each row in several dispatches, one after another, so that none takes longer than a driver
    /// allows. Rows are what any order of the groups of a dispatch may be, so parts change nothing but that.
    /// </summary>
    void RunInParts(int rows, int kernel)
    {
        while (preparation.Count > 0) Flush();
        for (var part = 0; part < parts; part++)
        {
            Add(Step.Work, Works, rows, 64);
            Add(Step.Cut, Works, rows, part, parts);
            waiting.Add(new(kernel, null, Write([]), Works++, rule, IsPart: true));
            Flush();
        }
    }

    /// <summary>
    /// Runs a kernel that finds totals in one pass in several dispatches, each with so many workgroups at most, because drivers end one that takes some seconds, and nobody knows how many
    /// pairs of a join there are. Its workgroups take one tile after another whichever dispatch they are of. In a loop there is one for all, because there are so many dispatches already.
    /// </summary>
    void RunInBatches(int rows, int[] numbers, int kernel)
    {
        var (start, batches) = (Write(numbers.Select(n => (uint)n)), isInLoop ? 1 : (int)((1L << 31) / GpuCommands.RowsAtOnce / groupsInBatch));
        for (var i = 0; i < batches; i++)
        {
            if (!isInLoop) steady.Add(Works);
            if (isSlow && !isLarge && !isInLoop && i > 0) beyond.Add(Works);
            Add(Step.Batch, Works, rows, GpuCommands.RowsAtOnce, i * groupsInBatch, i + 1 < batches ? groupsInBatch : 0);
            waiting.Add(new(kernel, null, start, Works++, rule, IsPart: isSlow && isLarge && !isInLoop, IsSaying: true));
        }
    }

    /// <summary>
    /// How many workgroups one of them has: so many that there are 16 for as many rows as have numbers, or, on a chip in the processor, 128, each in a submission of its own. Windows takes a
    /// card away from a submission that keeps it busy for some two seconds. All pairs of 30,000 rows with each other took AMD's chip
    /// in a Ryzen 7 7800X3D 2.3 s in all, and in one submission it was sometimes lost and sometimes not (2026-12-28). A rule that does more with a pair takes up to 36 ns for each
    /// (<see cref="GpuSession.IntegratedRow"/>), which is 0.6 s for the 17 million of one of these.
    /// </summary>
    readonly int groupsInBatch;

    readonly bool isSlow;

    /// <summary>
    /// Whether a join had more pairs than one of them takes in a run before. Until then a chip that may be slow gets only the first, in the submission of everything else, and a run that finds
    /// more pairs says so. Otherwise every small join there would be 256 submissions, because only the card knows how many pairs there are.
    /// </summary>
    readonly bool isLarge;

    /// <summary>The dispatches that are left out for that.</summary>
    readonly HashSet<int> beyond = [];

    public bool IsBeyond(int work) => beyond.Contains(work);

    readonly KernelArguments arguments = new();

    int Write(IEnumerable<uint> numbers)
    {
        while (script.Count % alignment != 0) script.Add(0);
        var start = script.Count;
        script.AddRange(numbers);
        if (script.Count == start) script.Add(0);
        PartSize = Math.Max(PartSize, script.Count - start);
        return start;
    }

    /// <summary>Ends a preparation. What follows can use what its kernels write, and the room of what only they needed.</summary>
    void Flush()
    {
        foreach (var add in lastSteps) add();
        lastSteps.Clear();
        if (preparation.Count == 0) return;
        CountPlaced();
        LeaveOut();
        Add(Step.End, 0);

        // The first word says how many there are, and whether it may be left out once its loop is over.
        steps.Add(new(-1, GpuCommands.Prepare, Write(preparation.Prepend((uint)(preparation.Count + 1) << 1)), -1, rule));
        steps.AddRange(waiting);
        preparation.Clear();
        waiting.Clear();
        ReleaseFinished();
        foreach (var add in nextSteps) add();
        nextSteps.Clear();
    }

    /// <summary>
    /// The dispatches outside of loops, in their order. A card takes some microseconds for one that has nothing to do, and much of what a command may need is needed by few inputs:
    /// merges of more rows than there are, or pairs beyond the first hundred million. So a run says which ones had nothing to do, and the next one does without them.
    /// </summary>
    readonly List<int> steady = [];

    readonly HashSet<int>? idle;

    public IReadOnlyList<int> Steady => steady;

    /// <summary>How many of them are left out.</summary>
    public int LeftOut { get; private set; }

    /// <summary>
    /// Leaves out those that had nothing to do in the runs before. Their arguments are still found, and if one of them says that there is something to do after all, the run ends before anything
    /// begins that was prepared with it.
    /// </summary>
    void LeaveOut()
    {
        if (idle is null && beyond.Count == 0) return;
        var known = waiting.Where(w => beyond.Contains(w.Work) || (idle is not null && steady.BinarySearch(w.Work) is >= 0 and var at && idle.Contains(at))).ToList();
        if (known.Count == 0) return;
        foreach (var one in known) Add(Step.MustBeIdle, one.Work);
        Add(Step.StopAll, waiting.Min(w => w.Work), waiting.Max(w => w.Work) + 1);
        waiting.RemoveAll(known.Contains);
        LeftOut += known.Count;
    }

    /// <summary>
    /// What a preparation does after everything that commands have asked of it, and what the next one does before that. Room that nobody may need in the end is given out last
    /// and given back first, so that no other column misses it.
    /// </summary>
    readonly List<Action> lastSteps = [], nextSteps = [];

    /// <summary>Follows what a preparation gives a place, and what it frees.</summary>
    void CountPlaced()
    {
        for (var i = 0; i < preparation.Count; i += 6)
        {
            var (step, slot) = ((Step)preparation[i], (int)preparation[i + 1]);
            if (step == Step.Release) placed.Remove(slot);
            if (step is not (Step.Place or Step.PlaceForNow or Step.Fit or Step.PlaceIfAllowed or Step.Lengthen or Step.Double or Step.Adopt or Step.Renew or Step.Move)) continue;
            placed.Add(slot);
            if (isInLoop) placedInLoop.Add(slot);
            mostPlaced = Math.Max(mostPlaced, placed.Count + placedInLoop.Count);
        }
    }

    void ReleaseFinished()
    {
        foreach (var slot in finished)
        {
            Add(Step.Release, slot);
            if (slot >= TemporarySlots) freeSlots.Push(slot);
        }

        finished.Clear();
    }

    /// <summary>
    /// Finds the total of the rows before each row, and after the last row the total of all. The result must have a
    /// place already.
    /// </summary>
    void Total(int source, int order, int rows, int result, bool isWide, bool hasTotal = true)
    {
        const int Group = GpuCommands.RowsInTotal;
        var (reduce, total) = isWide ? (GpuCommands.ReduceWide, GpuCommands.TotalWide) : (GpuCommands.ReduceNarrow, GpuCommands.TotalNarrow);
        var words = isWide ? 2 : 1;
        var (groups, larger) = (NewCount(), NewCount());
        Add(Step.Divide, groups, rows, Group);
        Add(Step.Divide, larger, groups, Group);
        var (first, second) = (NewSlot(), NewSlot());
        Place(first, groups, words);
        Place(second, larger, words);
        Run(reduce, rows, [rows, source, order, first], group: Group, above: Group);

        // So many rows that their groups need groups too only fit in a large heap.
        if (room > (long)Group * Group)
        {
            Run(reduce, groups, [groups, first, 0, second], group: Group, above: Group);
            Run(total, larger, [larger, second, 0, second, 0, 0], group: Group, above: 1);
        }

        Run(total, groups, [groups, first, 0, first, second, 0], group: Group, above: 1);
        Run(total, rows, [rows, source, order, result, first, hasTotal ? 1 : 0], group: Group, least: 1);
        finished.Add(first);
        finished.Add(second);
    }

    /// <summary>
    /// Below so many doublings merging takes so few passes that it is faster than going by digits: on cards of their own from 131,072 rows on (RTX 4070
    /// SUPER, 150,001 rows in 0.161 ms and not 0.176), on chips in the processor from 65,536 on (AMD 1.46 and not 1.73, Intel level at 100,003).
    /// </summary>
    public const int UsualDigitsFrom = 18, UsualDigitsFromInProcessor = 17;

    /// <summary>The same where a digit is not sorted by in one sweep.</summary>
    const int DigitsFromInSeveralPasses = 20;

    /// <param name="areSlots">Whether the words are places in the state already, and not columns.</param>
    IEnumerable<Pause> Sort(IReadOnlyList<int> words, int rows, int order, bool areSlots = false, int[]? turns = null, int[]? halves = null)
    {
        var slotsOfWords = areSlots ? words : [.. words.Select(Slot)];
        turns ??= new int[words.Count];
        halves ??= new int[words.Count];
        if (doublings >= digitsFrom) return SortByDigits(slotsOfWords, turns, halves, rows, order);
        Merge(slotsOfWords, turns, halves, rows, order);
        return [];
    }

    void Merge(IReadOnlyList<int> words, int[] turns, int[] halves, int rows, int order)
    {
        var spare = NewSlot();
        Place(spare, rows);
        int[] list = [words.Count, .. words, .. turns, .. halves];
        Run(GpuCommands.SortRuns, rows, [rows, order, spare, .. list], group: GpuCommands.RowsInRun);
        for (var i = 0; i < merges; i++)
            Run(GpuCommands.SortMerge, rows, [rows, order, spare, i, .. list], group: GpuCommands.RowsInRun, above: GpuCommands.RowsInRun << i);
        finished.Add(spare);
    }

    /// <summary>
    /// Sorts by some bits at a time, from the end of the number that the words of a row make to its beginning. Some rows show whether it is worth it
    /// to look at all. Then that number has no more bits than the values need, and rows that are in order by it stay where they are. Digits that do not
    /// differ take no time. A kernel always reads from the same slots, and slots exchange what they have after each digit that was sorted by.
    /// </summary>
    IEnumerable<Pause> SortByDigits(IReadOnlyList<int> words, int[] turns, int[] halves, int rows, int order)
    {
        var (one, few, many, some) = (Rows(Schedule.One), NewCount(), NewCount(), NewCount());
        Add(Step.Only, few, rows, GpuCommands.RowsInRun);
        Add(Step.Only, many, rows, GpuCommands.RowsInRun, 1);
        var (spare, ranges, difference, known) = (NewSlot(), NewSlot(), NewSlot(), GpuCommands.WordsOfRanges(words.Count));
        Place(spare, rows);
        Place(ranges, one, known);
        Place(difference, one);
        int[] list = [words.Count, .. words, .. turns, .. halves];
        Run(GpuCommands.SortRuns, few, [few, order, spare, .. list], group: GpuCommands.RowsInRun);
        Add(Step.If, some, one, many);
        Run(GpuCommands.SortSample, some, [many, ranges, digits.Bits, .. list], group: 1);

        // Keys that are one column are read there by the first pass, which then also says where a row was.
        var isColumn = digits.IsSwept && words.Count == 1 && halves[0] == 0;
        if (!isColumn)
        {
            Run(GpuCommands.Fill, one, [one, difference, 0]);
            Run(GpuCommands.Number, many, [many, order]);
        }

        Run(GpuCommands.SortRange, many, [many, ranges, .. list], group: 4096);
        var (isSorted, active, blocks, values) = (NewCount(), NewCount(), NewCount(), 1 << digits.Bits);
        var (keys, nextKeys, counts_) = (NewSlot(), NewSlot(), NewSlot());
        if (digits.IsSwept) Place(counts_, one, 4 * values);
        if (isColumn) CountDigits(many, many);
        yield return default;
        Add(Step.Hear, isSorted, ranges, known - 3);
        Add(Step.IfNot, active, many, isSorted);
        Add(Step.Divide, blocks, active, digits.Rows);
        if (isColumn)
        {
            // Rows that are in order stay where they are, and no pass says where that is.
            var staying = NewCount();
            Add(Step.If, staying, many, isSorted);
            Run(GpuCommands.Number, staying, [staying, order]);
        }

        Place(keys, active);
        Place(nextKeys, active);
        if (!digits.IsSwept) Place(counts_, blocks, values);
        for (var part = 0; part < words.Count; part++)
        {
            var (differs, isMore, next) = (NewCount(), NewCount(), NewCount());
            if (!isColumn)
            {
                Run(GpuCommands.SortKey, active, [active, order, keys, difference, part, ranges, .. list], group: GpuCommands.RowsInRun);
                yield return default;
                Add(Step.Hear, differs, difference);
                Add(Step.Hear, isMore, ranges, known - 2);
                Add(Step.If, next, active, isMore);
                if (digits.IsSwept) CountDigits(active, differs);
            }
            else Add(Step.Hear, differs, difference);

            if (digits.IsSwept)
            {
                Sweep(active, blocks, differs);
                yield return default;
                var isOdd = NewCount();
                Add(Step.IsOdd, isOdd, differs);
                Add(Step.Exchange, keys, nextKeys, isOdd, -1);
                Add(Step.Exchange, order, spare, isOdd, -1);
                active = next;
                Add(Step.Divide, blocks, active, digits.Rows);
                continue;
            }

            for (var shift = 0; shift < 32; shift += digits.Bits)
            {
                var (moved, places) = (NewCount(), NewCount());
                Add(Step.Digit, moved, active, differs, shift, values - 1);
                Add(Step.Divide, blocks, moved, digits.Rows);
                Add(Step.Scale, places, blocks, values);
                Run(digits.Count, moved, [moved, keys, counts_, shift], group: digits.Rows);
                Total(counts_, 0, places, counts_, isWide: false, hasTotal: false);
                Run(digits.Scatter, moved, [moved, keys, order, counts_, nextKeys, spare, shift], group: digits.Rows);
                yield return default;
                Add(Step.Exchange, keys, nextKeys, differs, shift, values - 1);
                Add(Step.Exchange, order, spare, differs, shift, values - 1);
            }

            active = next;
        }

        finished.AddRange([spare, ranges, difference, keys, nextKeys, counts_]);

        // How many keys have each digit is the same however they are ordered, so it is counted once for all four passes. Of keys made before, only the
        // digits that differ are counted, since there is no pass over the others.
        void CountDigits(int rows, int differs)
        {
            var all = NewCount();
            Add(Step.Scale, all, one, 4 * values);
            Run(GpuCommands.ClearSaid, all, [all]);
            Run(digits.CountsAll, rows, [rows, isColumn ? words[0] : keys, differs, isColumn ? 1 : 0, ranges, isColumn ? turns[0] : 0], group: digits.Counted);
            Run(GpuCommands.SweepStarts, one, [one, counts_, difference, isColumn ? 1 : 0, rows], group: values);
        }

        // All passes over a word at once: which digits differ is known, so each kernel knows where the one before it wrote. Places change hands after
        // the last. Beyond so many rows a word has no room for the pass that it is of, so what is said is cleared before each.
        void Sweep(int rows, int blocks, int differs)
        {
            var said = NewCount();
            Add(Step.Scale, said, blocks, values, 4);
            var isClearedOnce = room / 4 < 1L << bounds.SweptRowsInAPass;
            for (var shift = 0; shift < 32; shift += digits.Bits)
            {
                var moved = NewCount();
                Add(Step.Digit, moved, rows, differs, shift, values - 1);
                if (shift == 0 || !isClearedOnce) Run(GpuCommands.ClearSaid, said, [said]);
                Run(digits.Scatter, moved,
                    [moved, keys, order, counts_, nextKeys, spare, shift, differs, words[0], ranges, isColumn ? 1 : 0, isClearedOnce ? 28 : 30, turns[0], 0], group: digits.Rows);
            }
        }
    }

    void PlaceScattered(Scatter scatter)
    {
        if (scatter.Rest is not null || scatter.IsWhole == true) PlaceColumn(scatter.Result, Rows(scatter.Places));
        if (scatter.Rest is not { } rest) return;
        var words = Scaled(Rows(scatter.Places), WordsPerRow(scatter.Result));
        Run(GpuCommands.Fill, words, [words, Slot(scatter.Result), rest]);
    }

    /// <summary>
    /// Writes to places in any order. Many rows are first put together by the bits of their places above the lowest 16, in one pass of the sort. Then what is written at about the
    /// same time is for a few stretches of 65,536 places, which are in the card's cache. What is written moves along.
    /// </summary>
    IEnumerable<Pause> ScatterFar(Scatter scatter)
    {
        const int Region = 16;
        var (one, rows, at, value, result) = (Rows(Schedule.One), Rows(scatter.Rows), Slot(scatter.At), SlotOrNone(scatter.Value), Slot(scatter.Result));
        var (near, far, values, known) = (NewCount(), NewCount(), 1 << digits.Bits, GpuCommands.WordsOfRanges(1));
        Add(Step.Only, near, rows, 1 << bounds.FarFrom);
        Add(Step.Only, far, rows, 1 << bounds.FarFrom, 1);
        var (ranges, difference, counts_, all, words) = (NewSlot(), NewSlot(), NewSlot(), Scaled(one, 4 * values), Scaled(one, known));
        Place(ranges, words);
        Place(difference, one);
        Place(counts_, all);
        Run(GpuCommands.Scatter, near, [near, at, value, result]);
        Run(GpuCommands.Fill, words, [words, ranges, -1]);
        Run(GpuCommands.SortRange, far, [far, ranges, 1, at, 0, 0], group: 4096);
        Run(GpuCommands.ClearSaid, all, [all]);

        // The pass is told of a digit above its own that differs too, so that it keeps the places for whoever writes there.
        var above = Scaled(Scaled(one, 1 << 12), 1 << 12);
        Run(digits.CountsAll, far, [far, at, above, 1, ranges, 0], group: digits.Counted);
        Run(GpuCommands.SweepStarts, one, [one, counts_, difference, 1, far], group: values);
        yield return default;

        // Places that are in order are near each other already.
        var (isSorted, active, staying, blocks, said) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
        Add(Step.Hear, isSorted, ranges, known - 3);
        Add(Step.IfNot, active, far, isSorted);
        Add(Step.If, staying, far, isSorted);
        Add(Step.Divide, blocks, active, digits.Rows);
        Add(Step.Scale, said, blocks, values, 4);
        var (places, moved) = (NewSlot(), NewSlot());
        Place(places, active);
        Place(moved, active);
        Run(GpuCommands.Scatter, staying, [staying, at, value, result]);
        Run(GpuCommands.ClearSaid, said, [said]);
        Run(digits.Scatter, active, [active, places, moved, counts_, places, moved, Region, above, at, ranges, 1, room / 4 < 1L << bounds.SweptRowsInAPass ? 28 : 30, 0, value], group: digits.Rows);
        Run(GpuCommands.ScatterFar, active, [active, places, moved, result, ranges]);
        finished.AddRange([ranges, difference, counts_, places, moved]);
    }

    /// <summary>Whether the device has what <see cref="GpuCommands.KeepAtOnce"/> and its like need.</summary>
    bool HasAtOnce => digits.Bits == GpuCommands.WideDigits.Bits;

    /// <summary>
    /// Whether totals are found and used in one pass. On NVIDIA a short input takes a little longer that way than over a tree, by some 4 µs for
    /// a command on 16,384 rows (RTX 4070 SUPER and 5070 Laptop). AMD and Intel are faster in one pass at every size.
    /// </summary>
    bool IsAtOnce => HasAtOnce && doublings >= atOnceFrom;

    /// <summary>The row counts of pairs that nobody stores, because the one kernel that reads them finds them.</summary>
    readonly HashSet<int> unstored = [];

    /// <summary>Whether there are such pairs.</summary>
    public bool HasPairs => unstored.Count > 0;

    /// <summary>
    /// Whether the kernel that stores, of that number, has one after it that counts too, and the run takes that one. A kernel that is run in
    /// parts, so that a submission does not take long, is not one of them.
    /// </summary>
    /// <param name="rows">The row count that it goes over. Of pairs there may be many however small the inputs are, and in one pass nothing is stored for each.</param>
    bool IsInOnePass(int storing, int rows) =>
        (IsAtOnce || (HasAtOnce && unstored.Contains(rows))) && parts == 1 && storing + 1 < kernels.Count && GpuCommands.NeedsSubgroups(kernels[storing + 1]);

    /// <summary>Room for what the workgroups of a kernel that does it all in one pass say, zero at first. It is free to use after a pause.</summary>
    /// <param name="words">How many words say a total.</param>
    Saying Said(int rows, int words)
    {
        var (total, two, count, blocks) = (NewSlot(), NewCount(), NewCount(), NewCount());
        Add(Step.Divide, blocks, rows, GpuCommands.RowsAtOnce);
        Add(Step.Scale, count, blocks, words, words);
        Add(Step.Scale, two, Rows(Schedule.One), 2);
        Place(total, two);
        Run(GpuCommands.Fill, two, [two, total, 0]);
        return new(total, count);
    }

    /// <summary>A place for the total of all rows, in its second word, and where the state says how much workgroups say.</summary>
    readonly record struct Saying(int Total, int Words);

    /// <summary>Adds a kernel that does it all in one pass, after what its workgroups say has been cleared.</summary>
    void RunAtOnce(Saying said, string command, int rows, int[] numbers, int least = 0)
    {
        Run(GpuCommands.ClearSaid, said.Words, [said.Words]);
        Run(command, rows, numbers, group: GpuCommands.RowsAtOnce, least: least);
    }

    /// <summary>Writes the totals of a column of small numbers before each row into the places, one entry more than there are rows.</summary>
    IEnumerable<Pause> Totals(int source, int rows, int places)
    {
        if (!IsAtOnce)
        {
            Total(source, 0, rows, places, isWide: false);
            yield break;
        }

        var said = Said(rows, 2);
        yield return default;
        RunAtOnce(said, GpuCommands.TotalsAtOnce, rows, [rows, source, said.Total, places], least: 1);
        finished.Add(said.Total);
    }

    /// <summary>A new place for those totals.</summary>
    int PlaceTotals(int rows)
    {
        var places = NewSlot();
        Place(places, rows, more: 1);
        return places;
    }

    /// <summary>
    /// The totals before each group of rows, for <see cref="GpuCommands.Placed"/>, and after them the total of all.
    /// </summary>
    /// <param name="groups">Where the state says how many groups there are.</param>
    int PlacesOf(int source, int rows, out int groups, string? reduce = null)
    {
        groups = NewCount();
        Add(Step.Divide, groups, rows, GpuCommands.RowsInTotal);
        var places = NewSlot();
        Place(places, groups, more: 1);
        Run(reduce ?? GpuCommands.ReduceNarrow, rows, [rows, source, 0, places], group: GpuCommands.RowsInTotal);
        Total(places, 0, groups, places, isWide: false);
        return places;
    }

    void RunPlaced(string command, int rows, int[] numbers, int least = 0) => Run(command, rows, numbers, group: GpuCommands.RowsInTotal, least: least);

    IEnumerable<Pause> Expand(int starts, int sizes, int rows, int expanded, int owner, int row)
    {
        var places = PlaceTotals(rows);
        foreach (var pause in Totals(sizes, rows, places)) yield return pause;
        yield return default;
        finished.Add(places);
        Add(Step.Read, Rows(expanded), places, rows);
        PlaceColumn(owner, Rows(expanded));
        PlaceColumn(row, Rows(expanded));

        // The rows and what they expand to are merged, and every thread takes an equal share of both together.
        var (total, shares) = (NewCount(), NewCount());
        Add(Step.Add, total, rows, Rows(expanded));
        Add(Step.Divide, shares, total, GpuCommands.StepsInShare);
        Run(GpuCommands.Expand, shares, [shares, rows, places, starts, Slot(owner), Slot(row), total]);
        yield return default;
    }

    /// <summary>Where a command waits for the kernels it has added, before it adds more.</summary>
    readonly record struct Pause;

    /// <summary>
    /// Records commands that need nothing from each other. Each goes on to its next step together with the others, so
    /// they share their preparations.
    /// </summary>
    /// <param name="ended">The columns that no later command needs.</param>
    void Record(IEnumerable<Command> commands, IEnumerable<int> ended)
    {
        var running = commands.Select(c => (c.Rule, Steps: Record(c).GetEnumerator())).ToList();
        while (true)
        {
            var next = running.Where(r =>
            {
                rule = r.Rule;
                return r.Steps.MoveNext();
            }).ToList();

            // Commands that only prepare share the preparation of whatever comes next.
            if (waiting.Count > 0) Flush();
            if (next.Count == 0) break;
            running = next;
        }

        finished.AddRange(ended.Select(Slot));
        ReleaseFinished();
    }

    /// <summary>
    /// Gives the pushes of a loop their empty lists of rows that many wait for, before its first round. The push's kernel first says
    /// whether there are such rows at all. If not, the lists have no room, and nothing is dispatched for them.
    /// </summary>
    void PlaceHubs(Loop loop)
    {
        var pushes = loop.Body.OfType<Push>().ToList();
        if (pushes.Count == 0) return;
        var one = Rows(Schedule.One);
        var (single, two) = (Scaled(one, 1), Scaled(one, 2));
        var flags = pushes.Select(push =>
        {
            var flag = NewSlot();
            Place(flag, two);
            Run(GpuCommands.Fill, two, [two, flag, 0]);
            return flag;
        }).ToList();
        Flush();
        foreach (var (push, flag) in pushes.Zip(flags)) Run(null, PushGroups(push), [int.MinValue, flag], push.Kernel, group: 1);
        Flush();
        foreach (var (push, flag) in pushes.Zip(flags))
        {
            var (found, nothing, groups, words, full) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
            Add(Step.Scale, nothing, one, 0);
            Add(Step.Read, found, flag, nothing);
            Add(Step.Scale, full, one, 0, 2 + 3 * HubEntries);
            Add(Step.If, groups, Scaled(one, HubGroups), found);
            Add(Step.If, words, full, found, two);
            var (first, second) = (NewSlot(), NewSlot());
            foreach (var list in (int[])[first, second])
            {
                Place(list, words);
                Run(GpuCommands.Fill, two, [two, list, 0]);
            }

            finished.Add(flag);
            hubs[push] = (first, second, groups);
        }

        Flush();
    }

    /// <summary>How many workgroups a <see cref="Push"/> has for the rows of its facts.</summary>
    int PushGroups(Push push)
    {
        var groups = NewCount();
        Add(Step.Divide, groups, Rows(push.Facts[0]), RowsInPush);
        foreach (var fact in push.Facts.Skip(1))
        {
            var more = NewCount();
            Add(Step.Divide, more, Rows(fact), RowsInPush);
            Add(Step.Add, groups, groups, more);
        }

        return groups;
    }

    /// <summary>Records commands level by level.</summary>
    void Record(IReadOnlyList<IReadOnlyList<Command>> levels, Liveness liveness)
    {
        var position = 0;
        foreach (var level in levels)
        {
            IEnumerable<int> ended = [.. Enumerable.Range(position, level.Count).SelectMany(liveness.LastUsedBy)];
            position += level.Count;
            if (level is [Loop or Skip or Collapse or Advance])
            {
                if (level[0] is Loop loop) Record(loop);
                else if (level[0] is Skip skip) ended = Record(skip, ended);
                else if (level[0] is Advance advance) Record(advance);
                else Record((Collapse)level[0]);
                finished.AddRange(ended.Select(Slot));
                ReleaseFinished();
            }
            else
            {
                Record(level, ended);
            }

            begun.UnionWith(level.SelectMany(Liveness.WrittenBy));
        }
    }

    /// <summary>The columns that commands have written so far.</summary>
    readonly HashSet<int> begun = [];

    /// <summary>
    /// Records commands that may all have nothing to do. A kernel without rows takes its turn on the card like any other, so if they had nothing to do in the run
    /// before, only a look is recorded that this is so again: if it is not, the run needs them, like rounds that a loop lacks.
    /// </summary>
    /// <param name="ended">The columns that no later command needs.</param>
    /// <returns>Those of them that may have a place.</returns>
    IEnumerable<int> Record(Skip skip, IEnumerable<int> ended)
    {
        if (RoundsHere(1) > 0)
        {
            loopRounds.Add(new(Scaled(Rows(skip.Count), 1), 0));
            var all = Levels.Of(skip.Body);
            var own = ended.Intersect(Liveness.WrittenBy(skip)).Except(begun).ToHashSet();
            Record(all, new Liveness(own, [.. all.SelectMany(l => l)]));
            return ended.Where(c => !own.Contains(c));
        }

        // Its loops keep what is known of them, and so do passes that come before a queue.
        loopRounds.Add(new(-1, 0));
        foreach (var _ in skip.Body.Where(c => c is Mark { Swept: >= 0 } || (c is Loop loop && IsCounted(loop)))) loopRounds.Add(new(-1, RoundsHere(0)));
        foreach (var count in skip.Made) Add(Step.Subtract, Rows(count), Rows(Schedule.One), Rows(Schedule.One));
        Add(Step.Break, Rows(skip.Count));
        Add(Step.EndLoop, 1);
        var unmade = Liveness.WrittenBy(skip).Except(begun).ToHashSet();
        return ended.Where(c => !unmade.Contains(c));
    }

    /// <summary>Whether a run says how many rounds a loop took, because nobody knows it before.</summary>
    static bool IsCounted(Loop loop) => loop.Limit == 0 || loop.Rounds == Rounds.DoublingsInInput;

    /// <summary>
    /// Records the kernels of one round, and submits them once for each round there may be. Every round uses the same
    /// places in the state, so all of them are the same kernels. After a round without work they do nothing.
    /// </summary>
    void Record(Loop loop)
    {
        Flush();
        isInLoop = true;
        // The longest input says how many doublings are enough, but mostly few are needed or none, and each takes its time even without work. So a run that goes
        // on from another records as many as that one took, like for a loop without a limit.
        var isDoubling = loop.Rounds == Rounds.DoublingsInInput;
        var enough = isDoubling ? Math.Min(loop.Limit, doublings) : loop.Limit;
        var count = loop.Limit == 0 ? RoundsHere(mostRounds) : isDoubling ? Math.Min(enough, RoundsHere(enough)) : enough;

        // A command that goes over its rows several times makes as many rounds of one.
        var times = loop.Body.Select(c => c is Push push ? push.Times : 1).DefaultIfEmpty(1).Max();
        count = (count + times - 1) / times;
        PlaceHubs(loop);
        var first = steps.Count;
        var levels = Levels.Of(loop.Body);
        var ends = new Liveness(loop, [.. levels.SelectMany(l => l)]);
        var position = 0;
        foreach (var level in levels)
        {
            Record(level, Enumerable.Range(position, level.Count).SelectMany(ends.LastUsedBy));
            position += level.Count;
        }

        rule = -1;
        Repeat(first, count, IsCounted(loop) ? times : 0, IsCounted(loop) && (loop.Limit == 0 || count * times < enough));
        finished.AddRange(hubs.Values.SelectMany(h => new[] { h.First, h.Second }));
        hubs.Clear();
        foreach (var column in loop.Own) Add(Step.Release, Slot(column));
        if (leapGroups.Slot > 0) finished.Add(leapGroups.Slot);
        if (shortcuts.Firsts is not null) finished.AddRange([.. shortcutPlaces, shortcuts.Starts, shortcuts.All]);
        (shortcuts, shortcutPlaces, leapGroups) = (default, [], default);
        ReleaseFinished();
    }

    /// <summary>How many rounds each loop took whose number of rounds is not known from the start, and whether what may have nothing to do had something.</summary>
    public IReadOnlyList<RoundsTaken> LoopRounds => loopRounds;

    readonly List<RoundsTaken> loopRounds = [];

    /// <param name="Count">Where the state counts them, or -1 if they were not recorded.</param>
    /// <param name="Times">
    /// How many rounds one of them stands for, or zero for commands that only have nothing to do or something. Of what was not recorded, the number that was known.
    /// </param>
    public readonly record struct RoundsTaken(int Count, int Times);

    /// <summary>How many rounds are recorded of a loop without a limit of which nothing is known.</summary>
    public int MostRounds => mostRounds;

    /// <summary>How many rounds are recorded of the loop that is being recorded.</summary>
    /// <param name="unknown">What to take if no run before says it.</param>
    int RoundsHere(int unknown) => loopRounds.Count < rounds.Count ? rounds[loopRounds.Count] : unknown;

    /// <summary>The steps of the round being recorded that are a leap, if it has one.</summary>
    (int Start, int End) leap;

    /// <summary>Whether that finds shortcuts, which is done once.</summary>
    bool isLeapOnce;

    /// <summary>In which of the recorded rounds leaps begin.</summary>
    int leapsFrom;

    /// <summary>Whether a step is in a round. Rows know those that are in one group with them only in late rounds, and then all that spreads has to do with that.</summary>
    bool IsIn(int round, GpuStep step) =>
        round < RoundsBeforePeeling
            ? step.Command != GpuComponents.SpreadFar && step.Command != GpuComponents.StaysFar
            : step.Command != GpuComponents.Spread && step.Command != GpuComponents.LearnFurther && step.Command != GpuComponents.Stays;

    /// <summary>After how many of the recorded rounds chains are taken out of a graph before its strong groups are found. Most graphs are done by then.</summary>
    int RoundsBeforePeeling => bounds.RoundsBeforePeeling;

    /// <summary>
    /// After how many of the recorded rounds shortcuts are looked for. These take about as long as that, so both together never take more than
    /// about twice as long as the better one.
    /// </summary>
    int RoundsBeforeShortcuts => bounds.RoundsBeforeShortcuts;

    /// <summary>
    /// Goes over the rows of all rules again while that finds much that is new, or ever less, before anyone builds the lists of those that wait, as
    /// CUDA does it.
    /// </summary>
    void Sweep(Mark mark)
    {
        const int Passes = 16, Dense = 8, Much = 64, Less = 8;
        var (rows, factRows, one) = (Rows(mark.Rows), Rows(mark.SweptRows), Rows(Schedule.One));
        var (words, few, isDense, before, found, previous, none) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
        var total = NewSlot();
        Flush();
        Add(Step.Divide, words, factRows, 32);
        Add(Step.IfAtMost, few, rows, Scaled(factRows, Dense), one);
        Add(Step.IfNot, isDense, one, few);
        foreach (var zero in new[] { before, previous }) Add(Step.Subtract, zero, one, one);

        // Not to have looked is not to have found all. Where this is a part of a loop already, it is left to the queue.
        Add(Step.Scale, found, one, 1);
        // Every pass that is recorded takes its time, also where links are too few for any. So where the run before had too few, none is recorded, and what is left to spread goes to the queue, which
        // finds the same. Whether there are enough is found out all the same, for the run after this one.
        var isWorthIt = !isInLoop && RoundsHere(1) > 0;
        if (!isInLoop) loopRounds.Add(new(Scaled(isDense, 1), 0));
        if (isWorthIt)
        {
            Place(total, one);
            Run(GpuCommands.Fill, one, [one, total, 0]);
            Flush();
            isInLoop = true;
            var first = steps.Count;
            var (bar, isLittle, isMuch, isMore, isLess, goes) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
            Add(Step.Break, isDense);
            Run(GpuComponents.Marked, words, [words, Slot(mark.Swept), total]);
            Flush();
            var all = NewCount();
            Add(Step.Hear, all, total);
            Add(Step.Subtract, found, all, before);
            Add(Step.Scale, before, all, 1);
            Add(Step.Divide, bar, factRows, Much);
            Add(Step.IfAtMost, isLittle, found, bar, one);
            Add(Step.IfNot, isMuch, one, isLittle);
            Add(Step.IfAtMost, isMore, Scaled(found, Less), previous, found);
            Add(Step.Add, goes, isMuch, isMore);
            Add(Step.Scale, previous, found, 1);
            Add(Step.Break, goes);
            Run(null, rows, [], mark.Kernel);
            Flush();
            Repeat(first, Passes, 0, false);
            finished.Add(total);
        }

        Add(Step.Scale, Rows(mark.Left), found, 1);
        Add(Step.IfNot, none, words, found);
        Run(GpuCommands.Fill, none, [none, Slot(mark.Unspread), 0]);
        Flush();
    }

    /// <summary>For the shortcuts of the loop being recorded: how many there are, where those of each row begin, all of them, and the numbers of the facts' first rows.</summary>
    (int Made, int Starts, int All, int[] Firsts) shortcuts;

    /// <summary>For the leaps of the loop being recorded: where the group of each row is, and how many leaps there were.</summary>
    (int Slot, int Leaps) leapGroups;

    /// <summary>What they need until the loop is over.</summary>
    int[] shortcutPlaces = [];

    /// <summary>Repeats the steps since one, which are the first round.</summary>
    /// <param name="times">How many rounds each of them stands for, or zero if they are not counted.</param>
    /// <param name="isFailure">Whether it is a failure to need more.</param>
    void Repeat(int first, int count, int times, bool isFailure)
    {
        if (times > 0)
        {
            var taken = NewCount();
            Add(Step.Add, taken, taken, Rows(Schedule.One));
            loopRounds.Add(new(taken, times));
        }

        Flush();
        var round = steps.GetRange(first, steps.Count - first);

        // Leaps are worth a try after 1, 2, 4 and so on of these, and shortcuts once. In between even steps without work would take their time.
        List<GpuStep> plain = [.. round.Take(leap.Start - first), .. round.Skip(leap.End - first)];
        steps.RemoveRange(first, steps.Count - first);

        // The first round after the last one leaves nothing for its kernels to do, and the ones after that need not say so again. That
        // is so for what every round has, if a round ends in one place.
        var preparations = plain.Where(s => s.Work < 0).ToList();
        if (preparations.Sum(BreaksIn) == 1)
            foreach (var step in preparations) script[step.Script] |= 1;

        // A preparation is a dispatch, which takes a card as long as a small kernel. What a round only moves and frees at its end, with
        // no kernel after it, is done at the start of the next one by the preparation that is there anyway. So the first round goes
        // without it, and after the last one it is done by itself.
        var last = plain.Count > 1 && leap.Start == leap.End && count > 1 && plain[0].Work < 0 && plain[^1].Work < 0 && OnlyMoves(plain[^1]) ? plain[^1] : null;
        var joined = last is null ? null : plain[0] with { Script = Joined(last, plain[0]) };
        for (var i = 0; i < count; i++)
        {
            var steps_ = ((i == leapsFrom || (i >= leapsFrom && !isLeapOnce && (i & (i + 1)) == 0)) ? round : plain).Where(s => IsIn(i, s));
            if (last is not null) steps_ = i == 0 ? steps_.SkipLast(1) : steps_.SkipLast(1).Skip(1).Prepend(joined!);
            steps.AddRange(steps_);
        }

        if (last is not null) steps.Add(last);
        (leap, isLeapOnce, leapsFrom) = (default, false, 0);
        Add(Step.EndLoop, isFailure ? 1 : 0);
        isInLoop = false;
        placedInLoop.Clear();
    }

    /// <summary>Whether a preparation gives no kernel its work and ends no loop, so that it can wait for the next one.</summary>
    bool OnlyMoves(GpuStep step)
    {
        for (var at = step.Script + 1; script[at] != (uint)Step.End; at += 6)
            if ((Step)script[at] is Step.Work or Step.Break or Step.EndLoop) return false;
        return true;
    }

    /// <summary>The script of one preparation that does what two do, the one after the other.</summary>
    int Joined(GpuStep earlier, GpuStep later)
    {
        List<uint> words = [];
        foreach (var step in (GpuStep[])[earlier, later])
            for (var at = step.Script + 1; script[at] != (uint)Step.End; at += 6) words.AddRange(script.GetRange(at, 6));
        words.AddRange([(uint)Step.End, 0, 0, 0, 0, 0]);
        return Write(words.Prepend((uint)(words.Count + 1) << 1 | script[later.Script] & 1));
    }

    /// <summary>How many times a preparation may end a loop.</summary>
    int BreaksIn(GpuStep step)
    {
        var breaks = 0;
        for (var at = step.Script + 1; script[at] != (uint)Step.End; at += 6)
            if (script[at] == (uint)Step.Break) breaks++;
        return breaks;
    }

    void Record(Collapse collapse)
    {
        rule = collapse.Rule;
        Flush();
        CollapseSlots(Slot(collapse.From), Slot(collapse.To), Rows(collapse.Links), Rows(collapse.Rows), Slot(collapse.Group), collapse.IsEitherWay);
        rule = -1;
    }

    /// <summary>Records a <see cref="Canopy.Parallel.Collapse"/> of links and groups in places of the state.</summary>
    void CollapseSlots(int from, int to, int links, int rows, int group, bool isEitherWay)
    {
        if (isEitherWay)
        {
            Place(group, rows);
            Run(GpuCommands.Number, rows, [rows, group]);
            Run(GpuComponents.Unite, links, [links, from, to, rows, group]);
            Run(GpuComponents.Shorten, rows, [rows, group]);
            Run(GpuComponents.United, rows, [rows, group]);
            Flush();
            return;
        }

        var (above, below, mates, flags, left, next, changed) = (NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot());
        var (count, ends, vertices) = (NewCount(), NewCount(), NewCount());
        Place(group, rows);
        foreach (var slot in new[] { above, below, mates }) Place(slot, rows);
        foreach (var slot in new[] { flags, left, next }) Place(slot, links);
        Place(changed, Rows(Schedule.One));
        Run(GpuCommands.Fill, rows, [rows, group, 0]);
        Run(GpuCommands.Number, rows, [rows, mates]);
        Run(GpuComponents.Exists, links, [links, from, to, rows, flags]);
        Flush();
        Compact(links, 0);

        // Links are put in the order of the rows that they lead out of. A group of threads then holds links that follow each other,
        // and what it learns goes through them without waiting for others. The list of those that are left is all of them again.
        var (outs, starts, outFrom, outTo) = (NewSlot(), NewSlot(), NewSlot(), NewSlot());
        foreach (var slot in new[] { outFrom, outTo }) Place(slot, links);
        Place(outs, rows);
        Run(GpuCommands.Fill, rows, [rows, outs, 0]);
        Flush();
        Run(GpuComponents.CountOut, count, [count, left, from, outs]);
        Flush();
        Place(starts, rows, more: 1);
        Total(outs, 0, rows, starts, isWide: false);
        Flush();
        Run(GpuComponents.PlaceOut, count, [count, left, from, to, outs, starts, outFrom, outTo]);
        Flush();
        Run(GpuCommands.Number, count, [count, left]);
        Flush();
        (from, to) = (outFrom, outTo);
        finished.AddRange([outs, starts]);

        // Rounds until nobody learns more, and then the next phase, are all the same round here. A phase begins if the last
        // one ended, and ends if nothing changed. In between its kernels have no rows.
        Add(Step.Scale, ends, Rows(Schedule.One), 1);
        Flush();
        isInLoop = true;
        var first = steps.Count;
        Peel();
        Add(Step.If, vertices, rows, ends);
        Run(GpuComponents.Begin, vertices, [vertices, above, below, group]);
        Run(GpuCommands.Fill, Rows(Schedule.One), [Rows(Schedule.One), changed, 0]);
        for (var i = 0; i < 2; i++)
        {
            Run(GpuComponents.Spread, count, [count, left, from, to, above, below, changed]);
            Run(GpuComponents.LearnFurther, rows, [rows, above, below, group, changed]);
            Run(GpuComponents.SpreadFar, count, [count, left, from, to, above, below, changed, mates, group], group: 64 * GpuComponents.LinksEach);
        }

        Flush();
        var (news, active) = (NewCount(), NewCount());
        Add(Step.Hear, news, changed);
        Add(Step.IfNot, ends, Rows(Schedule.One), news);
        Add(Step.IfNot, active, count, news);
        Add(Step.IfNot, vertices, rows, news);
        Run(GpuComponents.Stays, active, [active, left, from, to, above, below, flags]);
        Run(GpuComponents.StaysFar, active, [active, left, from, to, above, below, flags, mates, group]);
        Run(GpuComponents.Assign, vertices, [vertices, above, below, group, mates]);
        Flush();
        var kept = NewCount();
        Compact(active, left, kept);
        Add(Step.If, count, kept, ends, count);
        Add(Step.Break, count);
        Repeat(first, RoundsHere(mostRounds), 1, true);

        var lowest = above;
        Run(GpuCommands.Fill, rows, [rows, lowest, -1]);
        Flush();
        Run(GpuComponents.First, rows, [rows, group, lowest, mates]);
        Flush();
        Run(GpuComponents.Name, rows, [rows, group, lowest]);
        finished.AddRange([above, below, mates, flags, left, next, changed, outFrom, outTo]);
        Flush();

        // Takes out rows that are in no group with others, because nothing leads to them or they lead nowhere. Whoever has one link in or out follows it, over doubling distances. So
        // whole chains go at once, and a tree of them in a few times.
        void Peel()
        {
            while (preparation.Count > 0) Flush();
            var start = steps.Count;
            var (counts, picks, twice, due, power, active) = (NewSlot(), NewSlot(), Scaled(rows, 2), NewCount(), NewCount(), NewCount());
            Add(Step.Leap, due, power, twice, twice);
            Add(Step.If, active, count, due);
            Place(counts, due);
            Place(picks, due);
            Run(GpuCommands.Fill, due, [due, counts, 0]);
            Flush();
            Run(GpuComponents.PickEnds, active, [active, left, from, to, mates, group, rows, counts, picks]);
            Flush();
            Run(GpuComponents.Pick, due, [due, rows, group, counts, picks, twice]);
            Flush();
            Run(GpuLeaping.Follow, power, [power, picks, twice, due]);
            Flush();
            var those = NewCount();
            Add(Step.If, those, rows, due);
            Run(GpuComponents.PeelPicked, those, [those, rows, group, picks, mates]);
            finished.AddRange([counts, picks]);
            while (preparation.Count > 0) Flush();
            (leap, leapsFrom) = ((start, steps.Count), RoundsBeforePeeling);
        }

        // Keeps the links that have a flag. The kernels always read from the same list, so the two lists change places.
        void Compact(int all, int list, int result = -1)
        {
            var places = PlacesOf(flags, all, out var groups);
            Flush();
            finished.Add(places);
            Add(Step.Read, result < 0 ? count : result, places, groups);
            if (list == 0) RunPlaced(GpuCommands.Keep, all, [all, flags, places, left]);
            else RunPlaced(GpuComponents.Compact, all, [all, flags, places, left, next]);
            Flush();
            if (list != 0) Add(Step.Exchange, left, next, ends, -1);
        }
    }

    /// <summary>
    /// Records a repeat whose rules are all in the same kernels. What is new of all facts is one list of items, and so is what they lead to. The state has
    /// some numbers for each source of rows, one after another, so that kernels find them.
    /// </summary>
    void Record(Advance advance)
    {
        rule = advance.Rule;
        Flush();
        var (one, facts, sources, stride) = (Rows(Schedule.One), advance.Facts, advance.Uses.Length, advance.RecordWords);
        var (before, first, rows) = (NewCounts(sources + 1), NewCounts(sources), NewCounts(sources));

        // Where the new rows of each fact are put.
        var writeFirst = NewCounts(facts.Length);

        // How many rows a part may find in a round, up to which item everything was done in it, and how many the first item has led to.
        var (mostFound, reached, ofFirst) = (NewCount(), NewCount(), NewCount());

        // How many items of each source were done in rounds before, of the rows that are being gone over.
        var done = NewCounts(sources);
        var grows = Array.ConvertAll(facts, _ => NewCount());
        var known = Array.ConvertAll(facts, f => Rows(f.Rows));
        var (logged, loggedBefore, nothing) = (NewCount(), NewCount(), NewCount());
        foreach (var count in known.Append(logged).Append(nothing)) Add(Step.Subtract, count, one, one);
        var (added, placed, begins, wrong, made, log, table) = (NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot());
        foreach (var (slot, size) in new[] { (added, facts.Length), (placed, facts.Length), (begins, facts.Length), (wrong, facts.Length), (made, Math.Max(advance.Made.Length, 1)) })
        {
            var words = Scaled(one, size);
            Place(slot, words);
            Run(GpuCommands.Fill, words, [words, slot, 0]);
        }

        // What finds facts by rows of a table that is finished has a place for each of them from the beginning.
        foreach (var fact in facts.Where(f => f.Places >= 0 && !facts.Any(g => g.Rows == f.Places)))
            foreach (var (column, value) in PlacesOf(fact))
            {
                PlaceColumn(column, Rows(fact.Places));
                Run(GpuCommands.Fill, Rows(fact.Places), [Rows(fact.Places), Slot(column), value]);
            }

        Settle(isFirst: true);
        Flush();
        Enlarge();
        Flush();
        // A closure's facts are made in lists until there are more than so many. Then they are found as rows of bits, which begin anew from what was there before the
        // rounds. Where those do not fit, the rounds go on.
        if (advance.Closure.Length == 0 || bounds.CloseAfter == int.MaxValue)
        {
            Rounds(null);
        }
        else
        {
            var (after, pending, stopped, over, resume) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
            Add(Step.Scale, after, Rows(advance.Closure[4]), Math.Min(bounds.CloseAfter, ushort.MaxValue));
            Flush();
            Rounds(items =>
            {
                Add(Step.Scale, pending, items, 1);
                Add(Step.IfAtMost, items, logged, after, pending);
                Add(Step.Scale, stopped, items, 1);
            });
            Add(Step.IfNot, over, pending, stopped);
            var isUsed = Close(advance, over);
            foreach (var count in known) Add(Step.IfNot, count, count, isUsed);
            Add(Step.IfNot, resume, over, isUsed);
            Flush();
            Rounds(items => Add(Step.If, items, items, resume));
        }

        finished.AddRange([added, placed, begins, log, table]);
        for (var i = 0; i < advance.Made.Length; i++) Add(Step.Hear, Rows(advance.Made[i]), made, i);
        for (var i = 0; i < facts.Length; i++)
        {
            if (facts[i].Problem is null && facts[i].TooDeep is null) continue;

            // Which of the two it was says what the number is.
            var (what, isDeep) = (NewCount(), NewCount());
            Add(Step.Hear, what, wrong, i);
            if (facts[i].TooDeep is { } deep)
            {
                Add(Step.Only, isDeep, what, 1, 1);
                Promise(isDeep, deep);
            }

            if (facts[i].Problem is { } problem) Promise(what, problem);
        }

        finished.AddRange([wrong, made]);
        Flush();
        rule = -1;

        void Rounds(Action<int>? stop)
        {
            isInLoop = true;
            var start = steps.Count;

            // Every part of rules goes over what the one before it has found, which is counted first.
            var (items, owner, member, nexts) = (NewCount(), 0, 0, 0);
            Add(Step.Scale, items, before + sources, 1);
            Add(Step.Scale, reached, before + sources, 1);
            Add(Step.Scale, ofFirst, one, 1);
            stop?.Invoke(items);
            Add(Step.Break, items);
            var records = new List<(int Count, int Slot)>();
            var owners = new List<int>();
            for (var p = 0; p < advance.Parts.Length; p++)
            {
                var part = advance.Parts[p];
                var (firsts, counted, next, record) = (0, 0, 0, 0);
                if (part.GoesOn)
                {
                    (firsts, counted, next) = (NewSlot(), NewSlot(), NewSlot());
                    Place(firsts, items);
                    Place(counted, items);
                    Place(next, items, p + 3);
                }

                if (part.HasFacts)
                {
                    records.Add((items, record = NewSlot()));
                    Place(record, items, stride);
                }

                Run(null, items, [items, firsts, counted, next, record, nexts, owner, member, before, first, rows, sources, done], advance.Kernel + p);
                if (p > 0) finished.AddRange([nexts, member]);
                if (!part.GoesOn) break;
                var places = PlaceTotals(items);
                foreach (var _ in Totals(counted, items, places)) Flush();

                // What is too much for this round is left for the next one.
                var (found, those, total, shares) = (NewCount(), NewCount(), NewCount(), NewCount());
                Run(GpuAdvancing.Limit, one, [items, places, mostFound, those, found, reached, ofFirst, owners.Count, .. owners], group: 1);
                Flush();
                finished.Add(counted);
                (owner, member) = (NewSlot(), NewSlot());
                owners.Insert(0, owner);
                Place(owner, found);
                Place(member, found);
                Add(Step.Add, total, those, found);
                Add(Step.Divide, shares, total, GpuCommands.StepsInShare);
                Run(GpuCommands.Expand, shares, [shares, those, places, firsts, owner, member, total]);
                if (part.HasLists) Run(GpuAdvancing.Walk, those, [those, places, firsts, next, p + 3, member]);
                finished.AddRange([firsts, places]);
                (items, nexts) = (found, next);
            }

            finished.AddRange(owners);
            Flush();

            // Every record could need a place of its own, and at most half of the places are used.
            var (all, most, renewed, again, claimed) = (NewCount(), NewCount(), NewCount(), NewCount(), NewSlot());
            Add(Step.Scale, all, records[0].Count, 1);
            foreach (var (count, _) in records.Skip(1)) Add(Step.Add, all, all, count);
            Add(Step.Add, most, logged, all);
            Add(Step.Renew, table, most, 2, renewed);
            Add(Step.If, again, logged, renewed);
            Place(claimed, all);
            var lists = records.SelectMany(r => new[] { r.Count, r.Slot });
            Run(GpuCommands.Fill, renewed, [renewed, table, -1]);
            var own = advance.Kernel + advance.Parts.Length;
            Run(null, again, [again, table, log], own + 2);
            Run(null, all, [all, table, log, claimed, added, made, advance.Made.Length, wrong, .. lists], own + 1);
            Settle(isFirst: false);
            Flush();
            Enlarge();
            Run(null, all, [all, stride, claimed, placed, begins, writeFirst, log, records.Count, .. lists], own);
            finished.AddRange([claimed, .. records.Select(r => r.Slot)]);
            Flush();
            Repeat(start, RoundsHere(mostRounds), 1, true);
        }

        int NewCounts(int count)
        {
            var result = NewCount();
            for (var i = 1; i < count; i++) NewCount();
            return result;
        }

        void Promise(int count, string problem)
        {
            Add(Step.MustEqual, nothing, count, promises.Count);
            promises.Add(problem);
        }

        static IEnumerable<(int Column, int Value)> PlacesOf(FlowTable fact) => fact.Firsts.Select(f => (f, -1)).Concat(fact.Sizes < 0 ? [] : [(fact.Sizes, 0)]);

        void Settle(bool isFirst) => Run(
            GpuAdvancing.Settle, one,
            [
                isFirst ? 1 : 0, added, placed, begins, logged, loggedBefore, before, first, rows, facts.Length, sources, writeFirst, mostFound, Allowed, reached, done,
                .. facts.SelectMany((f, i) => new[] { advance.Uses[i], known[i], grows[i], Slot(f.Columns[0]), WordsPerRow(f.Columns[0]) }),
                .. advance.Given.SelectMany((g, i) => new[] { advance.Uses[facts.Length + i], Rows(g), 0, 0, 0 }),
            ], group: 1);

        // Tables whose rows have no room get larger, and with them what has a place for each of their rows.
        void Enlarge()
        {
            var larger = new List<(int Old, int New, int How, int Made)>[facts.Length + 1];
            var total = NewCount();
            Add(Step.Subtract, total, one, one);
            for (var i = 0; i <= facts.Length; i++)
            {
                var mine = larger[i] = [];
                if (i == facts.Length)
                {
                    Grow(log, logged, stride, 0);
                    continue;
                }

                // What a column says it has to be written is nothing where its steps are left out.
                List<(int Column, int Words, int How)> columns =
                [
                    .. facts[i].Columns.Select(c => (Slot(c), WordsPerRow(c), 0)),
                    .. facts.Where(f => f.Places == facts[i].Rows).SelectMany(PlacesOf).Select(p => (Slot(p.Column), 1, p.Value)),
                ];
                var says = columns.ConvertAll(_ => { var made = NewCounts(); Add(Step.Subtract, made + 2, one, one); return made; });
                var skip = preparation.Count;
                Add(Step.Skip, grows[i]);
                foreach (var ((column, words, how), made) in columns.Zip(says)) GrowInto(mine, column, known[i], words, how, made);
                foreach (var heads in facts[i].Indexes)
                {
                    var spare = NewSlot();
                    Add(Step.Double, spare, Slot(heads), known[i], 2);
                    Add(Step.Add, total, total, spare + 1);
                    mine.Add((Slot(heads), spare, GpuAdvancing.Again, 0));
                }

                preparation[skip + 2] = (uint)((preparation.Count - skip) / 6 - 1);

                void Grow(int column, int needed, int words, int how) => GrowInto(mine, column, needed, words, how, NewCounts());
            }

            var entries = larger.SelectMany(l => l).ToList();
            Run(GpuAdvancing.Enlarge, total, [total, entries.Count, .. entries.SelectMany(e => new[] { e.Old, e.New, e.How, e.Made })]);
            Flush();
            for (var i = 0; i <= facts.Length; i++)
            {
                if (i < facts.Length) Add(Step.Skip, grows[i], larger[i].Count);
                foreach (var (old, spare, _, _) in larger[i])
                {
                    Add(Step.Adopt, old, spare);
                    freeSlots.Push(spare);
                }
            }

            // How many words a column has, had, and has to be written.
            int NewCounts()
            {
                var (first, _, _) = (NewCount(), NewCount(), NewCount());
                return first;
            }

            void GrowInto(List<(int, int, int, int)> list, int column, int needed, int words, int how, int made)
            {
                var spare = NewSlot();
                Add(Step.Lengthen, spare, column, needed, words, made);
                Add(Step.Add, total, total, made + 2);
                list.Add((column, spare, how, made));
            }
        }
    }

    /// <summary>
    /// Records a closure as rows of bits, if the rounds found too much to go on and there is room for the bits, as <c>CudaRecording.Close</c> does it.
    /// </summary>
    /// <param name="over">Not zero if the rounds stopped for it.</param>
    /// <returns>Where the state says whether rows of bits were taken.</returns>
    int Close(Advance advance, int over)
    {
        var closure = advance.Closure;
        var (isKeptFirst, allBefore, allLinks) = (closure[0] == 0, Rows(advance.Facts[0].Candidates), Rows(closure[4]));
        var (starts, ends, from, to) = (Slot(closure[2]), Slot(closure[3]), Slot(closure[5]), Slot(closure[6]));
        var (one, zero) = (Rows(Schedule.One), NewCount());
        Add(Step.Subtract, zero, one, one);

        // Unless the rounds stopped for it, everything here has no rows.
        var (links, before) = (NewCount(), NewCount());
        Add(Step.If, links, allLinks, over);
        Add(Step.If, before, allBefore, over);
        var quarter = NewCount();
        Add(Step.Divide, quarter, links, Math.Max(bounds.CloseLinksForPlace, 1));
        var (startCount, startValues, starting) = Numbered(before, closure[7], (before, starts));
        var (placeCount, placeValues, placed) = Numbered(quarter, closure[8], (links, from), (links, to), (before, ends));

        // Now that starts and places are counted, rows of bits are taken or not. Without them there is nothing to do from here on.
        var (verdict, isChosen) = (NewSlot(), NewCount());
        Place(verdict, one);
        Run(GpuClosing.Choose, one, [one, placeCount, startCount, links, before, Allowed, isKeptFirst ? 1 : 0, verdict, bounds.CloseLinksForPlace]);
        Flush();
        Add(Step.Hear, isChosen, verdict, 0);
        (links, before, placeCount, startCount) = (Chosen(links), Chosen(before), Chosen(placeCount), Chosen(startCount));
        int Chosen(int count)
        {
            var chosen = NewCount();
            Add(Step.IfAtMost, chosen, one, isChosen, count);
            return chosen;
        }

        finished.Add(verdict);
        Flush();

        // Places that lead to each other are one node.
        var (group, groups) = (NewSlot(), NewCount());
        CollapseSlots(placed[0], placed[1], links, placeCount, group, false);
        Flush();
        var (heads, numbered, groupOf) = (NewSlot(), PlaceTotals(placeCount), NewSlot());
        Place(heads, placeCount);
        Run(GpuClosing.Firsts, placeCount, [placeCount, group, heads]);
        foreach (var _ in Totals(heads, placeCount, numbered)) Flush();
        Flush();
        Add(Step.Read, groups, numbered, placeCount);
        Place(groupOf, placeCount);
        Run(GpuCommands.Take, placeCount, [placeCount, group, 1, numbered, groupOf, 1]);
        Flush();
        finished.AddRange([group, heads, numbered]);
        List<int> Grouped(params (int Rows, int Places)[] all) => all.Select(a =>
        {
            var result = NewSlot();
            Place(result, a.Rows);
            Run(GpuCommands.Take, a.Rows, [a.Rows, a.Places, 1, groupOf, result, 1]);
            return result;
        }).ToList();
        var ofGroups = Grouped((links, placed[0]), (links, placed[1]), (before, placed[2]));
        Flush();

        // Whoever begins with a value of the first column needs others. If that is a place, it can be reached from the starts of all before it. If it is a start, that is a node of
        // its own, which leads where its places do.
        var (nodes, all) = (NewCount(), NewCount());
        var (needs, needed, items) = (NewSlot(), NewSlot(), NewSlot());
        Add(Step.Add, nodes, groups, isKeptFirst ? startCount : zero);
        Add(Step.Add, all, links, isKeptFirst ? before : zero);
        Place(needs, all);
        Place(needed, all);
        Copy(links, ofGroups[isKeptFirst ? 0 : 1], needs, zero, zero);
        Copy(links, ofGroups[isKeptFirst ? 1 : 0], needed, zero, zero);
        if (isKeptFirst)
        {
            Copy(before, starting[0], needs, links, groups);
            Copy(before, ofGroups[2], needed, links, zero);
            Place(items, startCount);
            Run(GpuClosing.Count, startCount, [startCount, groups, items]);
        }
        else
        {
            Place(items, placeCount);
            Copy(placeCount, groupOf, items, zero, zero);
        }

        // Which bits are there at first: each place itself, or the starts that were found with it.
        var (own, ownNode, ownBit) = (isKeptFirst ? placeCount : before, NewSlot(), NewSlot());
        Place(ownNode, own);
        Place(ownBit, own);
        Copy(own, isKeptFirst ? groupOf : ofGroups[2], ownNode, zero, zero);
        if (isKeptFirst) Run(GpuClosing.Count, own, [own, zero, ownBit]);
        else Copy(own, starting[0], ownBit, zero, zero);
        var (itemCount, itemValues, bitCount, bitValues) = isKeptFirst ? (startCount, startValues, placeCount, placeValues) : (placeCount, placeValues, startCount, startValues);
        var (planned, words, whole, used, began, some, parts, isUsed) = (NewSlot(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
        Place(planned, Scaled(one, 7));
        Run(GpuClosing.Plan, one, [one, nodes, bitCount, all, itemCount, own, Allowed, planned]);
        Flush();
        foreach (var (count, word) in new[] { words, whole, used, began, some, parts, isUsed }.Select((c, i) => (c, i))) Add(Step.Hear, count, planned, word);
        finished.AddRange([.. ofGroups, .. placed, .. starting, groupOf, planned]);
        Flush();

        // The links between different nodes, in both directions.
        var (between, left, kept) = (NewSlot(), NewSlot(), NewCount());
        Place(between, some);
        Run(GpuComponents.Exists, some, [some, needed, needs, used, between]);
        var places = PlacesOf(between, some, out var blocks);
        Flush();
        Add(Step.Read, kept, places, blocks);
        Place(left, some);
        RunPlaced(GpuCommands.Keep, some, [some, between, places, left]);
        var (outs, ins, outStart, inStart, outTo, inFrom, unused, unused2) = (NewSlot(), NewSlot(), PlaceTotals(used), PlaceTotals(used), NewSlot(), NewSlot(), NewSlot(), NewSlot());
        foreach (var slot in new[] { outs, ins })
        {
            Place(slot, used);
            Run(GpuCommands.Fill, used, [used, slot, 0]);
        }

        Flush();
        Run(GpuComponents.CountOut, kept, [kept, left, needed, outs]);
        Run(GpuComponents.CountOut, kept, [kept, left, needs, ins]);
        Flush();
        Total(outs, 0, used, outStart, isWide: false);
        Total(ins, 0, used, inStart, isWide: false);
        foreach (var slot in new[] { outTo, inFrom, unused, unused2 }) Place(slot, kept);
        Flush();
        Run(GpuComponents.PlaceOut, kept, [kept, left, needed, needs, outs, outStart, unused, outTo]);
        Run(GpuComponents.PlaceOut, kept, [kept, left, needs, needed, ins, inStart, unused2, inFrom]);
        finished.AddRange([between, left, places, outs, ins, needs, needed, unused, unused2]);
        Flush();

        var (bits, gone, queue, counter, stamps) = (NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot());
        var (single, twice) = (Scaled(one, 1), Scaled(used, 2));
        foreach (var (slot, rows) in new[] { (bits, whole), (gone, used), (counter, single), (stamps, twice) })
        {
            Place(slot, rows);
            Run(GpuCommands.Fill, rows, [rows, slot, 0]);
        }

        Place(queue, used);
        Flush();
        Run(GpuClosing.Begin, began, [began, ownNode, ownBit, words, bits]);
        Run(GpuClosing.Ready, used, [used, inStart, queue, counter]);
        Flush();

        // Level by level, as far as a workgroup does not go on by itself.
        var (start, end, size, round) = (NewCount(), NewCount(), NewCount(), NewCount());
        Add(Step.Subtract, end, one, one);
        Add(Step.Subtract, round, one, one);
        Flush();
        isInLoop = true;
        var first = steps.Count;
        Add(Step.Scale, start, end, 1);
        Add(Step.Read, end, counter, zero);
        Add(Step.Subtract, size, end, start);
        Add(Step.Add, round, round, one);
        Add(Step.Break, size);
        Run(GpuClosing.Walk, size, [size, queue, start, words, inStart, inFrom, outStart, outTo, gone, queue, counter, bits, stamps, round, used], group: 1);
        Repeat(first, RoundsHere(mostRounds), 1, true);

        // How many facts each part of a row gives, and where they go.
        var (counted, begins, found) = (NewSlot(), PlaceTotals(parts), Rows(closure[9]));
        Place(counted, parts);
        Run(GpuClosing.CountBits, parts, [parts, words, items, bits, counted]);
        foreach (var _ in Totals(counted, parts, begins)) Flush();
        Flush();
        Add(Step.Read, found, begins, parts);
        PlaceColumn(closure[10], found);
        PlaceColumn(closure[11], found);
        Run(GpuClosing.Give, parts, [parts, words, items, bits, begins, itemValues, bitValues, Slot(closure[10]), Slot(closure[11])]);
        Flush();
        finished.AddRange([ownNode, ownBit, outStart, inStart, outTo, inFrom, gone, queue, counter, stamps, counted, begins, bits, items, startValues, placeValues]);
        Flush();
        return isUsed;

        void Copy(int rows, int source, int target, int targetFrom, int add) => Run(GpuClosing.Copy, rows, [rows, source, zero, target, targetFrom, add]);

        // Every value of some columns gets a number, in the order of the values: its distance to the least one, if there are at most as many such numbers as the limit says, and
        // otherwise its place among the values that there are. Gives how many numbers there are, the value of each, and the numbers of each column.
        (int Count, int Values, List<int> Numbers) Numbered(int limit, int isSigned, params (int Rows, int Values)[] columns)
        {
            var (bounds_, decided, isDirect, range, total) = (NewSlot(), NewSlot(), NewCount(), NewCount(), NewCount());
            var (two, three) = (Scaled(one, 2), Scaled(one, 3));
            Place(bounds_, two);
            Place(decided, three);
            Run(GpuCommands.Fill, two, [two, bounds_, 0]);
            Flush();
            foreach (var (rows, column) in columns) Run(GpuClosing.Range, rows, [rows, column, isSigned, bounds_]);
            Flush();
            Run(GpuClosing.Decide, one, [one, bounds_, limit, decided]);
            Flush();
            Add(Step.Hear, isDirect, decided, 0);
            Add(Step.Hear, range, decided, 1);
            Add(Step.Scale, total, zero, 1);
            var (offsets, sorted) = (new List<int>(), new List<int>());
            var numbers = new List<int>();
            foreach (var (rows, _) in columns)
            {
                var (offset, mine, next) = (total, NewCount(), NewCount());
                Add(Step.IfNot, mine, rows, isDirect);
                Add(Step.Add, next, total, mine);
                offsets.Add(offset);
                sorted.Add(mine);
                total = next;
                numbers.Add(NewSlot());
                Place(numbers[^1], rows);
            }

            var all = NewSlot();
            Place(all, total);
            for (var i = 0; i < columns.Length; i++)
            {
                var (rows, column) = columns[i];
                var direct = NewCount();
                Add(Step.IfNot, direct, rows, sorted[i]);
                Run(GpuClosing.Direct, direct, [direct, column, isSigned, decided, numbers[i]]);
                Run(GpuClosing.Turned, sorted[i], [sorted[i], column, offsets[i], all, isSigned]);
            }

            var (order, flags) = (NewSlot(), NewSlot());
            Place(order, total);
            Place(flags, total);
            var before = PlaceTotals(total);
            Flush();
            foreach (var _ in Sort([all], total, order, areSlots: true)) Flush();
            Flush();
            Run(GpuClosing.Heads, total, [total, all, order, flags]);
            foreach (var _ in Totals(flags, total, before)) Flush();
            Flush();
            var (distinct, count, values, place) = (NewCount(), NewCount(), NewSlot(), NewSlot());
            Add(Step.Read, distinct, before, total);
            Add(Step.Add, count, distinct, range);
            Place(values, count);
            Place(place, total);
            Run(GpuClosing.Number, total, [total, all, order, flags, before, place, values, isSigned]);
            Run(GpuClosing.DirectValues, range, [range, decided, isSigned, values]);
            Flush();
            for (var i = 0; i < columns.Length; i++) Run(GpuClosing.Copy, sorted[i], [sorted[i], place, offsets[i], numbers[i], zero, zero]);
            Flush();
            finished.AddRange([bounds_, decided, all, order, flags, before, place]);
            return (count, values, numbers);
        }
    }

    /// <summary>
    /// Lets every row learn from one that may be far away, if that is due. It takes about as long as the rounds after which it is,
    /// so both together never take more than about twice as long as the better one.
    /// </summary>
    void Leap(Push push)
    {
        while (preparation.Count > 0) Flush();
        var start = steps.Count;
        var (picks, rows, power, before) = (NewSlot(), NewCount(), NewCount(), NewCount());
        Add(Step.Subtract, before, Rows(push.News), Rows(push.News));
        var first = new int[push.Spreads.Length];
        for (var i = 0; i < first.Length; i++)
        {
            if (push.Spreads[i].New < 0) continue;
            first[i] = before;
            Add(Step.Add, before = NewCount(), first[i], Rows(push.Spreads[i].Rows));
        }

        Add(Step.If, before, before, Rows(push.News));
        Add(Step.Leap, rows, power, before, Rows(push.Rounds));
        Place(picks, rows);
        Run(GpuCommands.Fill, rows, [rows, picks, -1]);

        // The second leap puts rows in groups, which stay.
        var (one, those) = (Rows(Schedule.One), NewCount());
        if (leapGroups.Slot == 0) leapGroups = (NewSlot(), NewCount());
        var groups = leapGroups.Slot;
        Add(Step.IfNot, those, leapGroups.Leaps, groups + 1);
        Add(Step.If, those, rows, those);
        Add(Step.PlaceIfAllowed, groups, those, 1, Scaled(one, 1 << 12), Allowed);
        Add(Step.If, those, those, groups + 1);
        Add(Step.Add, leapGroups.Leaps, leapGroups.Leaps, OfLeap(one));
        Run(GpuCommands.Number, those, [those, groups]);
        foreach (var link in push.Links)
            foreach (var back in push.Links.Where(b => b.From == link.To && b.To == link.From))
            {
                var (from, links) = (Rows(push.Spreads[link.From].Rows), NewCount());
                if (link.Start < 0) Add(Step.Scale, links, from, 1);
                else Add(Step.Read, links, Slot(link.Start), from);
                Add(Step.If, links, links, those);
                Run(GpuLeaping.Unite, links, [links, link.Start < 0 ? 0 : Slot(link.Start), Slot(link.Members), first[link.From], Rows(push.Spreads[link.To].Rows),
                    back.Start < 0 ? 0 : Slot(back.Start), Slot(back.Members), first[link.To], from, groups]);
            }

        Run(GpuComponents.Shorten, those, [those, groups]);
        Run(GpuComponents.United, those, [those, groups]);
        for (var i = 0; i < first.Length; i++)
            if (push.Spreads[i].New >= 0)
                Run(GpuLeaping.Begin, OfLeap(Rows(push.Spreads[i].Rows)), [Rows(push.Spreads[i].Rows), Slot(push.Spreads[i].Known), first[i], picks, groups]);
        Flush();
        foreach (var link in push.Links)
        {
            var (from, to, links) = (Rows(push.Spreads[link.From].Rows), Rows(push.Spreads[link.To].Rows), NewCount());
            if (link.Start < 0) Add(Step.Scale, links, from, 1);
            else Add(Step.Read, links, Slot(link.Start), from);
            Run(GpuLeaping.Offer, OfLeap(links), [links, link.Start < 0 ? 0 : Slot(link.Start), Slot(link.Members), first[link.From], first[link.To], to, from, picks, Rows(push.Rounds), groups]);
        }

        Run(GpuLeaping.Follow, power, [power, picks, Rows(push.Rounds), rows]);
        for (var i = 0; i < first.Length; i++)
        {
            if (push.Spreads[i].New < 0) continue;
            var words = NewCount();
            Add(Step.Divide, words, Rows(push.Spreads[i].Rows), 32);
            Run(GpuLeaping.End, OfLeap(words), [words, Rows(push.Spreads[i].Rows), Slot(push.Spreads[i].Known), Slot(push.Spreads[i].New), first[i], picks, groups]);
        }

        finished.Add(picks);
        while (preparation.Count > 0) Flush();
        leap = (start, steps.Count);

        int OfLeap(int count)
        {
            var result = NewCount();
            Add(Step.If, result, count, rows);
            return result;
        }
    }

    /// <summary>Combines what the rows of each group have. Workgroups list what they have of groups that go on in others.</summary>
    void OverGroups((string All, string Others) kernels, int rows, int start, int groups, int order, int result, int[] numbers)
    {
        var (blocks, listed, list) = (NewCount(), NewCount(), NewSlot());
        Add(Step.Divide, blocks, rows, GpuCommands.RowsInTotal);
        Add(Step.Scale, listed, blocks, 2);
        Place(list, blocks, 6);
        numbers = [Slot(start), groups, SlotOrNone(order), Slot(result), list, .. numbers];
        Run(kernels.All, rows, [rows, .. numbers], group: GpuCommands.RowsInTotal);
        Run(kernels.Others, listed, [listed, .. numbers]);
        finished.Add(list);
    }

    /// <summary>
    /// Finds shortcuts along chains, and then along the chains of those, as long as each graph has at most half as many links as the one before. If
    /// the host does not allow the memory for that, there are none.
    /// </summary>
    void FindShortcuts(Push push)
    {
        // Trees with branches of branches need more graphs. What is left then is gone along as it is.
        const int Graphs = 4, Link = 5, Way = 5, EachPost = 12 + 3 * (1 + Link), Lookers = 64;
        while (preparation.Count > 0) Flush();
        var start = steps.Count;
        var one = Rows(Schedule.One);
        var (made, starts, all_, firsts) = shortcuts;
        var (due, samples, counted) = (NewCount(), NewCount(), NewSlot());
        Place(counted, one, 3);
        var three = Scaled(one, 3);
        Run(GpuCommands.Fill, three, [three, counted, 0]);
        Flush();
        Add(Step.Scale, samples, one, Lookers);
        Add(Step.If, samples, samples, Rows(push.News));
        Run(GpuShortcuts.Look, samples, [samples, counted, push.Links.Length, .. push.Links.SelectMany(l => new[] { Rows(push.Spreads[l.From].Rows), l.Start < 0 ? 0 : Slot(l.Start) })]);
        Flush();
        Add(Step.Hear, due, counted);
        Add(Step.If, due, due, Rows(push.News));
        var (rows, all, before) = (NewCount(), NewCount(), push.Links.Select(_ => NewCount()).ToArray());
        foreach (var zero in new[] { rows, all, made }) Add(Step.Subtract, zero, one, one);
        for (var i = 0; i < firsts.Length; i++)
        {
            if (push.Spreads[i].New < 0) continue;
            Add(Step.Scale, firsts[i], rows, 1);
            Add(Step.Add, rows, rows, Rows(push.Spreads[i].Rows));
        }

        for (var i = 0; i < before.Length; i++)
        {
            Add(Step.Scale, before[i], all, 1);
            Add(Step.Add, all, all, Rows(push.Links[i].Rows));
        }

        // The links, what comes before and after each, what leads to each row and the best words are one place, so that there is all of it or nothing.
        var (first, links, counting, previous, had, into, best) = (NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot());
        var (words, besides, isSome) = (Scaled(all, Link + 2), Scaled(all, 1, 1 << 12), NewCount());
        Add(Step.Add, words, words, Scaled(rows, 4));
        Add(Step.If, words, words, due);
        Add(Step.Divide, besides, besides, 1 << 8);
        Add(Step.Add, besides, besides, Scaled(one, 1 << 12));
        Add(Step.PlaceIfAllowed, first, words, 1, besides, Allowed);
        Add(Step.Part, links, first, one, 0);
        Add(Step.Part, previous, links, all, Link);
        Add(Step.Part, had, previous, all, 1);
        Add(Step.Part, into, had, all, 1);
        Add(Step.Part, best, into, rows, 3);
        Add(Step.Scale, counting, one, 0);
        Add(Step.Subtract, isSome, one, one);
        var count = NewCount();
        Add(Step.If, count, all, first + 1);
        for (var i = 0; i < before.Length; i++)
        {
            var (link, those) = (push.Links[i], NewCount());
            Add(Step.If, those, Rows(link.Rows), first + 1);
            Run(null, those, [those, links, before[i], firsts[link.From], firsts[link.To], Rows(push.Spreads[link.From].Rows), Rows(push.Spreads[link.To].Rows)], link.Kernel);
        }

        for (var i = 0; i < firsts.Length; i++)
        {
            var (fact, those) = (push.Spreads[i], NewCount());
            if (fact.New < 0) continue;
            Add(Step.If, those, Rows(fact.Rows), first + 1);
            Run(GpuShortcuts.Begin, those, [those, Slot(fact.Known), SlotOrNone(fact.Words), Turning(fact), firsts[i], best]);
        }

        // What each graph needs besides is known once the first has been looked at. No later one has more posts, and all together have at most three times as many.
        var (second, list, ways, next, flags, isEnd, found) = (NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot());
        for (var graph = 0; graph < Graphs; graph++)
        {
            foreach (var command in new[] { GpuShortcuts.Clear, GpuShortcuts.Arrive, GpuShortcuts.Connect, GpuShortcuts.Tally })
                Run(command, count, [count, links, counting, isSome, previous, had, into, counted]);
            Flush();
            var (links_, ended, posts, room, those) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
            Add(Step.Hear, links_, counted, 0);
            Add(Step.Hear, ended, counted, 1);
            Add(Step.Hear, posts, counted, 2);
            Add(Step.Scale, ended, ended, 2);
            Add(Step.IfAtMost, posts, ended, links_, posts);
            Add(Step.PlaceIfAllowed, second, posts, EachPost, besides, Allowed);
            Add(Step.If, posts, posts, second + 1);
            Add(Step.Divide, room, second + 1, EachPost);
            Add(Step.Part, list, second, one, 0);
            Add(Step.Part, ways, list, room, 1);
            Add(Step.Part, next, ways, room, Way);
            Add(Step.Part, flags, next, room, Way);
            Add(Step.Part, isEnd, flags, room, 1);
            Add(Step.Part, found, isEnd, room, 3);
            Add(Step.If, those, count, posts);
            var places = PlacesOf(had, those, out _, GpuShortcuts.ReducePosts);
            Flush();
            finished.Add(places);
            RunPlaced(GpuShortcuts.List, those, [those, had, places, list]);
            Run(GpuShortcuts.Walk, posts, [posts, list, links, previous, had, best, ways]);

            // The distance doubles until it is as long as there are posts, or as often as that is even.
            for (var i = 0; i < (doublings + 1) / 2 * 2; i++) Run(GpuShortcuts.Double, posts, [posts, (i & 1) == 0 ? ways : next, (i & 1) == 0 ? next : ways]);
            Run(GpuShortcuts.Give, posts, [posts, list, links, ways, best, flags]);
            var ends = PlacesOf(flags, posts, out var groups);
            Flush();
            finished.Add(ends);
            Add(Step.Read, count, ends, groups);
            Add(Step.If, count, count, posts);
            RunPlaced(GpuShortcuts.Shorten, posts, [posts, flags, ends, list, links, ways, found, isEnd, made]);
            Flush();
            Add(Step.Part, links, found, made, Link);
            Add(Step.Part, counting, isEnd, made, 1);
            Add(Step.Scale, isSome, one, 1);
            Add(Step.Add, made, made, count);
        }

        // Those of each row are put together where the links and the posts were.
        var several = NewCount();
        Add(Step.If, several, rows, made);
        Add(Step.Part, starts, into, rows, 1);

        // What finds where they begin writes one number even for no rows, so there must be room for that in any case.
        Add(Step.If, starts, starts, first + 1, counted);
        Add(Step.Part, all_, second, one, 0);
        Run(GpuCommands.Fill, several, [several, into, 0]);
        Run(GpuShortcuts.Count, made, [made, found, into]);
        Total(into, 0, several, starts, isWide: false);
        Run(GpuShortcuts.Order, made, [made, found, into, starts, all_]);
        for (var i = 0; i < firsts.Length; i++)
        {
            var (fact, those) = (push.Spreads[i], NewCount());
            if (fact.New < 0) continue;
            Add(Step.Divide, those, Rows(fact.Rows), 32);
            Add(Step.If, those, those, first + 1);
            Run(GpuShortcuts.End, those, [those, Rows(fact.Rows), Slot(fact.Known), Slot(fact.New), firsts[i], best, SlotOrNone(fact.Words), Turning(fact)]);
        }

        while (preparation.Count > 0) Flush();
        shortcutPlaces = [first, second];
        finished.AddRange([links, counting, previous, had, into, best, list, ways, next, flags, isEnd, found, counted]);
        (leap, isLeapOnce, leapsFrom) = ((start, steps.Count), true, RoundsBeforeShortcuts);
    }

    /// <summary>What turns the words of a fact round if the largest is the best.</summary>
    static int Turning(SpreadFact fact) => fact.Words >= 0 && !fact.IsSmallest ? -1 : 0;

    int SlotOrNone(int column) => column < 0 ? 0 : Slot(column);

    /// <summary>Adds the kernels of a command, pausing wherever one needs what another wrote.</summary>
    IEnumerable<Pause> Record(Command command)
    {
        switch (command)
        {
            // The kernel that only counts is left out where the next but one counts and stores.
            case Apply counted when IsInOnePass(counted.Kernel + 1, counted.Rows):
                break;

            case Apply apply:
            {
                var entries = Enumerable.Range(0, apply.Writes.Length).Select(apply.ScaleOf).Distinct().ToDictionary(s => s, s => s == 1 ? Rows(apply.Rows) : Scaled(Rows(apply.Rows), s));
                for (var i = 0; i < apply.Writes.Length; i++) PlaceColumn(apply.Writes[i], entries[apply.ScaleOf(i)]);
                if (parts == 1) Run(null, Rows(apply.Rows), [], apply.Kernel);
                else RunInParts(Rows(apply.Rows), apply.Kernel);
                break;
            }

            case Keep keep when HasAtOnce:
            {
                var said = Said(Rows(keep.Rows), 2);
                yield return default;
                PlaceColumn(keep.Index, Rows(keep.Rows));
                RunAtOnce(said, GpuCommands.KeepAtOnce, Rows(keep.Rows), [Rows(keep.Rows), Slot(keep.Flags), said.Total, Slot(keep.Index)]);
                yield return default;
                finished.Add(said.Total);
                Add(Step.Read, Rows(keep.Kept), said.Total, Rows(Schedule.One));
                break;
            }

            case Keep keep:
            {
                var places = PlacesOf(Slot(keep.Flags), Rows(keep.Rows), out var groups);
                yield return default;
                finished.Add(places);
                Add(Step.Read, Rows(keep.Kept), places, groups);
                PlaceColumn(keep.Index, Rows(keep.Kept));
                RunPlaced(GpuCommands.Keep, Rows(keep.Rows), [Rows(keep.Rows), Slot(keep.Flags), places, Slot(keep.Index)]);
                break;
            }

            // The kernels that read the pairs find them in where each row's begin, so only that is kept.
            case Expand { Places: { } kept } expand:
                PlaceColumn(kept, Rows(expand.Rows), more: 1);
                unstored.Add(expand.Expanded);
                foreach (var pause in Totals(Slot(expand.Count), Rows(expand.Rows), Slot(kept))) yield return pause;
                yield return default;
                Add(Step.Read, Rows(expand.Expanded), Slot(kept), Rows(expand.Rows));
                break;

            case Expand expand:
                foreach (var pause in Expand(Slot(expand.Start), Slot(expand.Count), Rows(expand.Rows), expand.Expanded, expand.Owner, expand.Row))
                    yield return pause;
                break;

            case Sort sort:
                PlaceColumn(sort.Order, Rows(sort.Rows));
                foreach (var pause in Sort(sort.Words, Rows(sort.Rows), Slot(sort.Order), turns: sort.Turns, halves: sort.Halves)) yield return pause;
                break;

            case Grouping grouping:
                foreach (var pause in Record(grouping)) yield return pause;
                break;

            case Divide divide:
            {
                var rows = Rows(divide.Rows);
                if (IsAtOnce)
                {
                    var said = Said(rows, 2);
                    yield return default;
                    PlaceColumn(divide.Start, rows, more: 1);
                    RunAtOnce(said, GpuCommands.GroupsAtOnce, rows, [rows, SlotOrNone(divide.Order), said.Total, Slot(divide.Start), divide.Words.Length, .. divide.Words.Select(Slot)], least: 1);
                    yield return default;
                    finished.Add(said.Total);
                    Add(Step.Read, Rows(divide.Groups), said.Total, Rows(Schedule.One));
                    break;
                }

                var flags = NewSlot();
                Place(flags, rows);
                Run(GpuCommands.Begins, rows, [rows, SlotOrNone(divide.Order), flags, divide.Words.Length, .. divide.Words.Select(Slot)]);
                yield return default;
                var places = PlacesOf(flags, rows, out var groups);
                yield return default;
                finished.AddRange([flags, places]);
                Add(Step.Read, Rows(divide.Groups), places, groups);
                PlaceColumn(divide.Start, Rows(divide.Groups), more: 1);
                RunPlaced(GpuCommands.Starts, rows, [rows, flags, places, Slot(divide.Start), Rows(divide.Groups)], least: 1);
                break;
            }

            case Pick pick:
                PlaceColumn(pick.Row, Rows(pick.Groups));
                Run(GpuCommands.Pick, Rows(pick.Groups), [Rows(pick.Groups), SlotOrNone(pick.Order), Slot(pick.Start), pick.Last ? 1 : 0, Slot(pick.Row)]);
                break;

            case PickBest best:
                PlaceColumn(best.Row, Rows(best.Groups));
                Run(GpuCommands.Fill, Rows(best.Groups), [Rows(best.Groups), Slot(best.Row), -1]);
                OverGroups(GpuCommands.PickBest, Rows(best.Rows), best.Start, Rows(best.Groups), best.Order, best.Row, [best.Words.Length, best.Last ? 1 : 0, .. best.Words.Select(Slot)]);
                break;

            case GroupTotal total:
            {
                PlaceColumn(total.Total, Rows(total.Groups));
                var words = Scaled(Rows(total.Groups), 2);
                Run(GpuCommands.Fill, words, [words, Slot(total.Total), 0]);
                OverGroups(GpuCommands.GroupTotal, Rows(total.Rows), total.Start, Rows(total.Groups), total.Order, total.Total, [Slot(total.Value)]);
                break;
            }

            case Parallel.RunningTotal running when IsAtOnce:
            {
                PlaceColumn(running.Before, Rows(running.Rows));
                var said = Said(Rows(running.Rows), 4);
                yield return default;
                RunAtOnce(said, GpuCommands.RunningAtOnce, Rows(running.Rows), [Rows(running.Rows), Slot(running.Amount), said.Total, Slot(running.Before)]);
                finished.Add(said.Total);
                break;
            }

            case Parallel.RunningTotal running:
                PlaceColumn(running.Before, Rows(running.Rows));
                Total(Slot(running.Amount), 0, Rows(running.Rows), Slot(running.Before), isWide: true, hasTotal: false);
                break;

            case Take take:
                foreach (var column in take.To) PlaceColumn(column, Rows(take.Rows));
                Run(GpuCommands.Take, Rows(take.Rows), [Rows(take.Rows), Slot(take.Index), take.From.Length, .. Copies(take.From, take.To)]);
                break;

            case Concat concat:
            {
                var before = new int[concat.Rows.Length + 1];
                before[0] = NewCount();
                for (var i = 0; i < concat.Rows.Length; i++)
                    Add(Step.Add, before[i + 1] = i + 1 == concat.Rows.Length ? Rows(concat.Total) : NewCount(), before[i], Rows(concat.Rows[i]));
                foreach (var column in concat.To) PlaceColumn(column, Rows(concat.Total));
                for (var i = 0; i < concat.Rows.Length; i++)
                    Run(GpuCommands.Append, Rows(concat.Rows[i]), [Rows(concat.Rows[i]), before[i], concat.To.Length, .. Copies(concat.From[i], concat.To)]);
                break;
            }

            // Only the host wants that, and writes it itself.
            case Scatter numbers when schedule.Numbers.TryGetValue(numbers.Result, out var isRead) && !isRead: break;

            case Scatter scatter when scatter.At >= 0 && doublings > bounds.FarFrom && digits.IsSwept && WordsPerRow(scatter.Result) == 1:
                PlaceScattered(scatter);
                foreach (var pause in ScatterFar(scatter)) yield return pause;
                break;

            case Scatter scatter:
                PlaceScattered(scatter);
                Run(WordsPerRow(scatter.Result) == 2 ? GpuCommands.ScatterWide : GpuCommands.Scatter, Rows(scatter.Rows), [Rows(scatter.Rows), SlotOrNone(scatter.At), SlotOrNone(scatter.Value), Slot(scatter.Result)]);
                break;

            case Quotient quotient: Add(Step.Divide, Rows(quotient.Result), Rows(quotient.Rows), quotient.By); break;

            case Gather gather:
            {
                // Whoever looks for a key looks in some place, so there is always one, even if it is empty.
                var (rows, places, counted) = (Rows(gather.Rows), NewCount(), NewSlot());
                Add(Step.If, places, Rows(gather.Places), Rows(gather.Places), Rows(Schedule.One));
                Place(counted, places);
                Run(GpuCommands.Fill, places, [places, counted, 0]);
                Run(GpuCommands.CountKeys, rows, [rows, Slot(gather.Key), places, counted]);
                yield return default;
                PlaceColumn(gather.Start, places, more: 1);
                foreach (var pause in Totals(counted, places, Slot(gather.Start))) yield return pause;
                yield return default;
                var members = NewCount();
                Add(Step.Read, members, Slot(gather.Start), places);
                if (gather.InOrder != true)
                {
                    PlaceColumn(gather.Members, members);
                    Run(GpuCommands.PlaceKeys, rows, [rows, Slot(gather.Key), places, counted, Slot(gather.Start), SlotOrNone(gather.Value), Slot(gather.Members)]);
                }
                else if (HasAtOnce && doublings >= digitsFrom && doublings >= sortsBucketsFrom)
                {
                    // Rows of a key arrive in any order, and putting them in their lists and the lists in order takes longer on some cards than
                    // sorting all rows by their keys, which keeps rows of equal keys in their order, and puts those that are left out last.
                    PlaceColumn(gather.Members, rows);
                    foreach (var pause in Sort([gather.Key], rows, Slot(gather.Members))) yield return pause;
                }
                else
                {
                    // Where all lists are short, each row is put in its key's list, and the lists are put in order where they are. If some list is
                    // long, all rows are sorted by their keys instead. Which of the two it is is known before any row is moved.
                    var (long_, many, unsorted, short_, resorted, first) = (NewSlot(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
                    PlaceColumn(gather.Members, rows);
                    Place(long_, Rows(Schedule.One));
                    Run(GpuCommands.Fill, Rows(Schedule.One), [Rows(Schedule.One), long_, 0]);
                    Run(GpuCommands.FindLongKeys, places, [places, Slot(gather.Start), long_]);
                    yield return default;
                    Add(Step.Subtract, first, Rows(Schedule.One), Rows(Schedule.One));
                    Add(Step.Read, many, long_, first);
                    Add(Step.IfNot, unsorted, rows, many);
                    Add(Step.IfNot, short_, places, many);
                    Add(Step.If, resorted, rows, many);
                    Run(GpuCommands.PlaceKeys, unsorted, [unsorted, Slot(gather.Key), places, counted, Slot(gather.Start), SlotOrNone(gather.Value), Slot(gather.Members)]);
                    Run(GpuCommands.OrderKeys, short_, [short_, Slot(gather.Start), Slot(gather.Members)]);
                    foreach (var pause in Sort([gather.Key], resorted, Slot(gather.Members))) yield return pause;
                    finished.Add(long_);
                }

                finished.Add(counted);
                break;
            }

            case Push push:
            {
                var groups = PushGroups(push);

                var hasShortcuts = push.Links.Any(l => l.Kernel >= 0);
                if (hasShortcuts && shortcuts.Firsts is null)
                {
                    // There are none before the loop looks for them, which only one that may take long does.
                    shortcuts = (NewCount(), NewSlot(), NewSlot(), [.. push.Spreads.Select(_ => NewCount())]);
                }

                int[] numbers = hasShortcuts ? [shortcuts.Starts, shortcuts.All, shortcuts.Made, .. shortcuts.Firsts.Where((_, i) => push.Spreads[i].New >= 0)] : [];
                var (first, second, more) = hubs[push];
                var all = NewCount();
                Add(Step.Add, all, groups, more);
                for (var i = 0; i < push.Times; i++) Run(null, all, [i & 1, first, second, .. numbers], push.Kernel, group: 1);
                yield return default;
                Add(Step.Hear, Rows(push.News), Slot(push.Changed));
                Add(Step.Scale, Rows(push.Rounds), Rows(push.Rounds), 1, push.Times);
                if (hasShortcuts && (RoundsHere(mostRounds) + push.Times - 1) / push.Times > RoundsBeforeShortcuts) FindShortcuts(push);
                else if (!hasShortcuts && push.Links.Length > 0) Leap(push);
                break;
            }

            // Where each word's numbers go is found in one pass over the words, and then each word puts its own there.
            case Unpack unpack when IsAtOnce:
            {
                var words = Rows(unpack.Words);
                var places = PlaceTotals(words);
                var said = Said(words, 2);
                yield return default;
                RunAtOnce(said, GpuCommands.BitTotalsAtOnce, words, [words, Slot(unpack.Bits), said.Total, places], least: 1);
                yield return default;
                finished.AddRange([said.Total, places]);
                Add(Step.Read, Rows(unpack.Kept), places, words);
                PlaceColumn(unpack.Index, Rows(unpack.Kept));
                Run(GpuCommands.UnpackEach, words, [words, Slot(unpack.Bits), places, Slot(unpack.Index)]);
                break;
            }

            case Unpack unpack:
            {
                var places = PlacesOf(Slot(unpack.Bits), Rows(unpack.Words), out var groups, GpuCommands.ReduceBits);
                yield return default;
                finished.Add(places);
                Add(Step.Read, Rows(unpack.Kept), places, groups);
                PlaceColumn(unpack.Index, Rows(unpack.Kept));
                RunPlaced(GpuCommands.Unpack, Rows(unpack.Words), [Rows(unpack.Words), Slot(unpack.Bits), places, Slot(unpack.Index)]);
                break;
            }

            // The kernels that find each result in one pass come after those of the other way.
            case Fold fold when IsInOnePass(fold.Kernel + 2, fold.Rows) && fold.Results.All(r => r.Counted >= 0):
            {
                foreach (var (i, result) in fold.Results.Index())
                {
                    // What is stored is not known before, so there is room for a row from each.
                    var rows = Rows(fold.Rows);
                    var said = Said(rows, 2);
                    var entries = result.Scale == 1 ? rows : Scaled(rows, result.Scale);
                    foreach (var column in result.Columns) PlaceColumn(column, entries);
                    Run(GpuCommands.ClearSaid, said.Words, [said.Words]);
                    Run(null, rows, [said.Total], fold.Kernel + 3 + i, group: GpuCommands.RowsAtOnce, isSaying: true);
                    yield return default;
                    finished.Add(said.Total);
                    Add(Step.Read, Rows(result.Rows), said.Total, Rows(Schedule.One));
                }

                break;
            }

            case Fold fold:
            {
                var (rows, blocks) = (Rows(fold.Rows), NewCount());
                var (maps, starts) = (NewSlot(), NewSlot());
                Add(Step.Divide, blocks, rows, fold.GroupRows);
                Place(maps, blocks, fold.MapWords);
                Place(starts, blocks, fold.StartWords, fold.StartWords);
                Run(null, rows, [maps, starts], fold.Kernel, group: fold.GroupRows);
                Run(null, Rows(Schedule.One), [maps, starts], fold.Kernel + 1, group: 1);
                yield return default;
                foreach (var result in fold.Results)
                {
                    if (result.Counted >= 0) Add(Step.Read, Rows(result.Rows), starts, Scaled(blocks, fold.StartWords, result.Counted));
                    var entries = result.Scale == 1 ? Rows(result.Rows) : Scaled(Rows(result.Rows), result.Scale);
                    foreach (var column in result.Columns) PlaceColumn(column, entries);
                    if (result.Flags >= 0) PlaceColumn(result.Flags, rows);
                }

                Run(null, rows, [maps, starts], fold.Kernel + 2, group: fold.GroupRows);
                finished.AddRange([maps, starts]);
                break;
            }

            // There may be far more pairs than there is room for, if few of them are kept. So what is kept gets the room that is free. Only if that was too little is
            // it done again, when it is known how much is needed.
            case Emplace emplace when IsInOnePass(emplace.Kernel, emplace.Rows) && !emplace.FindsSizes && unstored.Contains(emplace.Rows):
            {
                var (rows, made, again) = (Rows(emplace.Rows), Rows(emplace.Made), NewCount());
                var said = Said(rows, 2);
                lastSteps.Add(() =>
                {
                    for (var (i, words) = (0, emplace.Writes.Sum(WordsPerRow)); i < emplace.Writes.Length; words -= WordsPerRow(emplace.Writes[i++]))
                        Add(Step.PlaceForNow, Slot(emplace.Writes[i]), rows, WordsPerRow(emplace.Writes[i]), words);
                });
                Run(GpuCommands.ClearSaid, said.Words, [said.Words]);
                RunInBatches(rows, [said.Total], emplace.Kernel + 1);
                nextSteps.Add(() =>
                {
                    Add(Step.Read, made, said.Total, Rows(Schedule.One));
                    Add(Step.Subtract, again, Rows(Schedule.One), Rows(Schedule.One));
                    foreach (var column in emplace.Writes) Add(Step.IfShort, again, made, WordsPerRow(column), Slot(column), rows);
                    foreach (var column in emplace.Writes) Add(Step.Fit, Slot(column), made, WordsPerRow(column), again);
                });
                yield return default;
                var words = NewCount();
                Add(Step.If, words, said.Words, again);
                Run(GpuCommands.ClearSaid, words, [said.Words]);
                RunInBatches(again, [said.Total], emplace.Kernel + 1);
                yield return default;
                finished.Add(said.Total);
                break;
            }

            case Emplace emplace when IsInOnePass(emplace.Kernel, emplace.Rows) && !emplace.FindsSizes:
            {
                // What is stored is not known before, so there is room for a row from each.
                var rows = Rows(emplace.Rows);
                var said = Said(rows, 2);
                foreach (var column in emplace.Writes) PlaceColumn(column, rows);
                Run(GpuCommands.ClearSaid, said.Words, [said.Words]);
                Run(null, rows, [said.Total], emplace.Kernel + 1, group: GpuCommands.RowsAtOnce, isSaying: true);
                yield return default;
                finished.Add(said.Total);
                Add(Step.Read, Rows(emplace.Made), said.Total, Rows(Schedule.One));
                break;
            }

            case Emplace emplace:
            {
                var places = PlaceTotals(Rows(emplace.Rows));
                foreach (var pause in Totals(Slot(emplace.Sizes), Rows(emplace.Rows), places)) yield return pause;
                yield return default;
                finished.Add(places);
                Add(Step.Read, Rows(emplace.Made), places, Rows(emplace.Rows));
                foreach (var column in emplace.Writes) PlaceColumn(column, Rows(emplace.Made));
                Run(null, Rows(emplace.Rows), [places], emplace.Kernel);
                break;
            }

            case Chain chain:
            {
                // Rows that are findable already stay so, unless there is no room for more.
                var (rows, done, left, renewed) = (Rows(chain.Rows), NewCount(), NewCount(), NewCount());
                var longer = new List<(int To, int From)>();
                Lengthen([.. chain.Words.Append(chain.Next).Select(c => (c, 1))], rows, done, longer);
                Add(Step.Renew, Slot(chain.Heads), rows, 2, renewed, done);
                Add(Step.Subtract, left, rows, done);
                Run(GpuCommands.Fill, renewed, [renewed, Slot(chain.Heads), -1]);
                yield return default;
                foreach (var (to, from) in longer)
                {
                    Add(Step.Adopt, to, from);
                    freeSlots.Push(from);
                }

                Run(null, left, [left, done], chain.Kernel);
                yield return default;
                Add(Step.Scale, done, rows, 1);
                break;
            }

            case Merge merge:
                foreach (var pause in Record(merge)) yield return pause;
                break;

            case Cover cover:
            {
                var merge = covered[cover.Fact];
                var adopt = CoverRows(merge);
                yield return default;
                adopt();
                break;
            }

            case Count count:
            {
                PlaceColumn(count.Numbers, Rows(Schedule.One), more: count.Results.Length - 1);
                var numbers = Scaled(Rows(Schedule.One), count.Results.Length);
                Run(GpuCommands.Fill, numbers, [numbers, Slot(count.Numbers), 0]);
                Run(null, Rows(count.Rows), [], count.Kernel);
                yield return default;
                for (var i = 0; i < count.Results.Length; i++) Add(Step.Hear, Rows(count.Results[i]), Slot(count.Numbers), i);
                break;
            }

            case Update update: Run(null, Rows(update.Rows), [], update.Kernel); break;

            case Either either: Add(either.IfNone == true ? Step.IfNot : Step.If, Rows(either.Result), Rows(either.Rows), Rows(either.Condition)); break;

            case Mark mark:
                Run(null, Rows(mark.Rows), [], mark.Kernel);
                if (mark.Swept >= 0) Sweep(mark);
                break;

            case MustEqual equal:
                Add(Step.MustEqual, Rows(equal.Expected), Rows(equal.Actual), promises.Count);
                promises.Add(equal.Problem);
                break;

            case Unsupported missing: throw new NotSupportedException($"The WebGPU back end does not have {missing.What} yet.");

            case Break ending:
            {
                var work = NewCount();
                Add(Step.Scale, work, Rows(ending.Counts[0]), 1);
                foreach (var count in ending.Counts.Skip(1)) Add(Step.Add, work, work, Rows(count));
                Add(Step.Break, work);
                break;
            }

            case Carry carry:
                foreach (var (from, to) in carry.From.Zip(carry.To)) Add(Step.Move, Slot(to), Slot(from));
                foreach (var (from, to) in carry.CountsFrom.Zip(carry.CountsTo)) Add(Step.Scale, Rows(to), Rows(from), 1);
                break;

            case Tally tally: Add(Step.Add, Rows(tally.Total), Rows(tally.Total), Rows(tally.Rows)); break;

            case WriteBytes write:
            {
                var pieces = write.Pieces == 1 ? Rows(write.Rows) : Scaled(Rows(write.Rows), write.Pieces);
                var places = PlaceTotals(pieces);
                foreach (var pause in Totals(Slot(write.Length), pieces, places)) yield return pause;
                yield return default;
                finished.Add(places);
                Add(Step.Read, Rows(write.Size), places, pieces);
                var words = NewCount();
                Add(Step.Divide, words, Rows(write.Size), 4);
                PlaceColumn(write.Output, words);
                Run(
                    GpuCommands.WriteBytes, words,
                    [words, pieces, places, Slot(write.First), Slot(write.Second), Slot(write.Third), SlotOrNone(write.Input), Slot(write.Output), Rows(write.Size)],
                    group: GpuCommands.WordsInWrite);
                break;
            }

            default: throw new NotSupportedException(command.GetType().Name);
        }
    }

    /// <summary>The growing facts by number.</summary>
    readonly Dictionary<int, Merge> covered = [];

    /// <summary>
    /// Gives columns room for exactly so many rows. One that cannot get longer where it is is copied to another place, and takes that once it is
    /// there, which is what is added to <paramref name="longer"/>. Each has its own count of what is copied, which is nothing where it stayed.
    /// </summary>
    /// <param name="rows">Where the state has how many rows there is to be room for.</param>
    /// <param name="known">Where it has how many rows there is something in.</param>
    void Lengthen(IReadOnlyList<(int Column, int Words)> columns, int rows, int known, List<(int To, int From)> longer)
    {
        foreach (var (column, words) in columns)
        {
            var spare = NewSlot();
            var (made, _, _) = (NewCount(), NewCount(), NewCount());
            var copied = NewCount();
            Add(Step.Lengthen, spare, Slot(column), rows, words, made);
            Add(Step.If, copied, known, spare + 1);
            Run(GpuCommands.Append, copied, [copied, NewCount(), 1, Slot(column), spare, words]);
            longer.Add((Slot(column), spare));
        }
    }

    /// <summary>Lets every row that facts are about have a place in what finds them. Returns what to do once that is written.</summary>
    Action CoverRows(Merge merge)
    {
        var made = new List<(int Column, int Spare)>();
        foreach (var (column, value) in new[] { (merge.Index, -1), (merge.First, -1), (merge.Count, 0), (merge.Stamps, 0) })
        {
            if (column < 0) continue;
            var (spare, size, _, _) = (NewSlot(), NewCount(), NewCount(), NewCount());
            Add(Step.Lengthen, spare, Slot(column), Rows(merge.KeyRows), 1, size);
            Run(GpuGrowing.Widen, size, [size, Slot(column), spare, size + 1, value, spare + 1]);
            made.Add((column, spare));
        }

        return () =>
        {
            foreach (var (column, spare) in made)
            {
                Add(Step.Adopt, Slot(column), spare);
                freeSlots.Push(spare);
            }
        };
    }

    /// <summary>How many places there are is chosen on the card, so the rows are grouped both ways: one of the two has none.</summary>
    static int CountOf(int place) => place - GpuState.FirstCount;

    IEnumerable<Pause> Record(Grouping grouping)
    {
        var (sort, divide) = (grouping.Sort, grouping.Divide);
        var (rows, words, one) = (Rows(sort.Rows), sort.Words, Rows(Schedule.One));
        var (hashed, sorted, places, found) = (NewCount(), NewCount(), NewCount(), NewCount());
        var (sample, chosen) = (NewSlot(), NewSlot());
        var sampled = Scaled(one, GpuHashing.WordsOfSample);
        Place(sample, sampled);
        Place(chosen, one);
        Run(GpuCommands.Fill, sampled, [sampled, sample, 0]);
        Run(GpuHashing.Sample, one, [one, rows, sample, chosen, words.Length, .. words.Select(Slot), (int)Math.Min(bounds.HashRows, int.MaxValue)], group: 1);
        yield return default;
        Add(Step.Hear, places, chosen, 0);
        Add(Step.If, hashed, rows, places);
        var (slots_, placeOf, firsts, counted) = (NewSlot(), NewSlot(), NewSlot(), NewSlot());
        var two = Scaled(one, 2);
        Place(slots_, places);
        Place(firsts, places);
        Place(placeOf, hashed);
        Place(counted, two);
        Run(GpuCommands.Fill, places, [places, slots_, 0]);
        Run(GpuCommands.Fill, places, [places, firsts, -1]);
        Run(GpuCommands.Fill, two, [two, counted, 0]);
        Run(GpuHashing.Find, hashed, [hashed, slots_, places, placeOf, firsts, counted, words.Length, .. words.Select(Slot)]);
        yield return default;
        finished.AddRange([sample, chosen]);

        // Rows go by the table if there is one and it was not given up, and otherwise they are sorted.
        var (over, used) = (NewCount(), NewCount());
        Add(Step.Hear, over, counted, 1);
        Add(Step.IfNot, found, hashed, over);
        ByTable.Add(found);
        Add(Step.IfNot, sorted, rows, found);
        Add(Step.If, used, places, found);

        // What the table has for each group: where it is, which column it is for, its words, and what to take from them.
        var given = new List<(int From, int Column, int Width, int Less)>();
        foreach (var part in grouping.Body.Skip(2))
        {
            switch (part)
            {
                case Pick pick:
                    given.Add((firsts, pick.Row, 1, 0));
                    break;
                case GroupTotal total:
                {
                    var (made, size) = (NewSlot(), Scaled(used, 2));
                    Place(made, size);
                    Run(GpuCommands.Fill, size, [size, made, 0]);
                    Run(GpuHashing.Total, found, [found, placeOf, Slot(total.Value), made]);
                    given.Add((made, total.Total, 2, 0));
                    break;
                }
                case PickBest best:
                {
                    var made = NewSlot();
                    Place(made, used);
                    Run(GpuCommands.Fill, used, [used, made, 0]);
                    Run(GpuHashing.Best, found, [found, placeOf, made, best.Words.Length, best.Last ? 1 : 0, .. best.Words.Select(Slot)]);
                    given.Add((made, best.Row, 1, 1));
                    break;
                }
            }
        }

        // Only the groups are put in order.
        var (flags, listed, order, groups) = (NewSlot(), NewSlot(), NewSlot(), NewCount());
        Place(flags, used);
        Run(GpuHashing.Flags, used, [used, slots_, flags]);
        var counts_ = PlacesOf(flags, used, out var blocks);
        yield return default;
        Add(Step.Read, groups, counts_, blocks);
        Add(Step.If, groups, groups, found);
        Place(listed, groups);
        RunPlaced(GpuCommands.Keep, used, [used, flags, counts_, listed]);
        int[] keys = [.. words.Select(_ => NewSlot())];
        foreach (var key in keys) Place(key, groups);
        Run(GpuHashing.Words, groups, [groups, listed, firsts, words.Length, .. words.Zip(keys, (w, k) => new[] { Slot(w), k }).SelectMany(p => p)]);
        yield return default;
        finished.AddRange([counts_, flags, placeOf, slots_, counted]);
        Place(order, groups);
        foreach (var pause in Sort(keys, groups, order, areSlots: true, turns: sort.Turns)) yield return pause;
        yield return default;
        finished.AddRange(keys);
        var results = given.ConvertAll(g => (g.From, To: NewSlot(), g.Column, g.Width, g.Less));
        foreach (var result in results)
        {
            var size = Scaled(groups, result.Width);
            Place(result.To, size);
            Run(GpuHashing.Give, groups, [groups, order, listed, result.From, result.To, result.Width, result.Less]);
        }

        yield return default;
        finished.AddRange(results.Select(r => r.From).Concat([listed, order, firsts]).Distinct());

        // The other way. Its commands are the same, but for the count of rows.
        foreach (var command in grouping.Body)
        {
            var other = command switch
            {
                Sort c => c with { Rows = CountOf(sorted) },
                Divide c => c with { Rows = CountOf(sorted) },
                GroupTotal c => c with { Rows = CountOf(sorted) },
                PickBest c => c with { Rows = CountOf(sorted) },
                _ => command,
            };
            foreach (var pause in Record(other)) yield return pause;
            yield return default;
        }

        Add(Step.If, Rows(divide.Groups), groups, found, Rows(divide.Groups));
        foreach (var result in results)
        {
            Add(Step.Adopt, Slot(result.Column), result.To);
            freeSlots.Push(result.To);
        }
    }

    IEnumerable<Pause> Record(Merge merge)
    {
        covered[merge.Fact] = merge;
        var (candidates, known) = (Rows(merge.Rows), Rows(merge.KnownRows));
        var (isSet, isDirect) = (merge.Combine == GrownCombine.Union, merge.KeyRows >= 0);
        var held = merge.Held;
        var identity = isSet ? merge.KeyWords + merge.ValueWords : merge.KeyWords;
        Action? adopt = null;
        var (total, isNewTable) = (NewCount(), NewCount());
        if (isDirect) adopt = CoverRows(merge);
        if (merge.Slots >= 0)
        {
            // Every candidate could need a place of its own, and at most half of the places are used.
            Add(Step.Add, total, known, candidates);
            Add(Step.Renew, Slot(merge.Slots), total, 2, isNewTable);
            Run(GpuCommands.Fill, isNewTable, [isNewTable, Slot(merge.Slots), -1]);
        }

        yield return default;
        adopt?.Invoke();
        var again = NewCount();
        if (merge.Slots >= 0)
        {
            Add(Step.If, again, known, isNewTable);
            Run(GpuGrowing.Rehash, again, [again, Slot(merge.Slots), identity, .. held.Take(identity).Select(Slot)]);
            yield return default;
        }

        var (flags, found) = (NewSlot(), NewSlot());
        Place(flags, candidates);
        Place(found, candidates);
        if (isDirect && !isSet)
            Run(GpuGrowing.FindRow, candidates, [candidates, Slot(merge.Index), flags, found, Slot(merge.From[0])]);
        else
            Run(
                GpuGrowing.Find, candidates,
                [
                    candidates, Slot(merge.Slots), flags, found, isDirect && merge.Limit > 0 ? Slot(merge.Count) : 0, isDirect ? Slot(merge.From[0]) : 0, identity,
                    .. merge.Words.Take(identity).Select(Slot), .. held.Take(identity).Select(Slot),
                ]);
        yield return default;
        var places = PlacesOf(flags, candidates, out var groups);
        yield return default;

        var (added, before, after) = (NewCount(), NewCount(), NewCount());
        Add(Step.Read, added, places, groups);
        Add(Step.Scale, before, known, 1);
        Add(Step.Add, after, known, added);
        List<(int Column, int Words)> grown = [.. merge.Known.Select(c => (c, WordsPerRow(c))), .. held.Append(merge.Next).Where(c => c >= 0).Select(c => (c, 1))];
        var longer = new List<(int To, int From)>();
        Lengthen(grown, after, before, longer);
        yield return default;
        foreach (var (to, from) in longer)
        {
            Add(Step.Adopt, to, from);
            freeSlots.Push(from);
        }

        List<int[]> columns = [.. merge.From.Zip(merge.Known, (a, b) => new[] { Slot(a), Slot(b), WordsPerRow(a) })];
        List<int[]> words = [.. merge.Words.Zip(held, (a, b) => (a, b)).Where(p => p.b >= 0).Select(p => new[] { Slot(p.a), Slot(p.b), 1 })];
        RunPlaced(GpuGrowing.Add, candidates, [candidates, flags, places, found, before, columns.Count + words.Count, .. columns.Concat(words).SelectMany(c => c)]);
        yield return default;
        Add(Step.Scale, known, after, 1);
        var keys = Slot(merge.Known[0]);
        var changed = isDirect ? Slot(merge.Changed) : 0;
        finished.Add(places);
        if (isSet)
        {
            if (merge.Next >= 0)
            {
                Run(GpuGrowing.Link, added, [added, before, keys, Slot(merge.First), Slot(merge.Next), Slot(merge.Count)]);
                yield return default;
                if (merge.Limit > 0) Run(GpuGrowing.Limit, added, [added, before, keys, Slot(merge.Count), merge.Limit]);
            }

            Add(Step.Scale, Rows(merge.NewRows), added, 1);
            PlaceColumn(merge.New, added);
            Run(GpuGrowing.ListNew, added, [added, before, Slot(merge.New), 0, 0]);
            finished.AddRange([flags, found]);
            if (!isDirect) yield break;
            var isFirst = NewSlot();
            Place(isFirst, added);
            Run(GpuGrowing.Stamp, added, [added, before, keys, Slot(merge.Stamps), isFirst]);
            yield return default;
            var firsts = PlacesOf(isFirst, added, out groups);
            yield return default;
            Add(Step.Read, Rows(merge.ChangedRows), firsts, groups);
            PlaceColumn(merge.Changed, Rows(merge.ChangedRows));
            RunPlaced(GpuGrowing.ListSets, added, [added, isFirst, firsts, before, keys, Slot(merge.Stamps), changed]);
            finished.AddRange([isFirst, firsts]);
            yield break;
        }

        if (merge.ValueWords == 0)
        {
            ListAll(added);
            finished.AddRange([flags, found]);
            yield break;
        }

        var (best, better, broken) = (NewSlot(), NewSlot(), NewSlot());
        Place(best, after);
        Place(broken, Rows(Schedule.One));
        Run(GpuCommands.Fill, after, [after, best, -1]);
        Run(GpuCommands.Fill, Rows(Schedule.One), [Rows(Schedule.One), broken, 0]);
        yield return default;
        var isOnly = merge.Combine == GrownCombine.Only;
        Run(
            GpuGrowing.Best, candidates,
            [
                candidates, flags, found, best, merge.Combine == GrownCombine.Largest ? 1 : 0, isOnly ? broken : 0, merge.ValueWords,
                .. merge.Words.Skip(merge.KeyWords).Select(Slot), .. held.Skip(merge.KeyWords).Select(Slot),
            ]);
        yield return default;
        if (isOnly)
        {
            var isBroken = NewCount();
            Add(Step.Hear, isBroken, broken);
            Add(Step.MustEqual, NewCount(), isBroken, promises.Count);
            promises.Add(merge.Problem);
            ListAll(added);
            finished.AddRange([flags, found, best, better, broken]);
            yield break;
        }

        Place(better, candidates);
        List<int[]> values = [.. columns.Concat(words)];
        Run(GpuGrowing.Improve, candidates, [candidates, flags, found, best, before, better, values.Count, .. values.SelectMany(c => c)]);
        yield return default;
        var improved = PlacesOf(better, candidates, out groups);
        yield return default;
        var (count, all) = (NewCount(), NewCount());
        Add(Step.Read, count, improved, groups);
        Add(Step.Add, all, added, count);
        ListAll(all);
        RunPlaced(GpuGrowing.ListBetter, candidates, [candidates, better, improved, added, found, Slot(merge.New), changed, isDirect ? Slot(merge.From[0]) : 0]);
        finished.AddRange([flags, found, best, better, broken, improved]);

        void ListAll(int rows)
        {
            Add(Step.Scale, Rows(merge.NewRows), rows, 1);
            PlaceColumn(merge.New, rows);
            if (isDirect)
            {
                Add(Step.Scale, Rows(merge.ChangedRows), rows, 1);
                PlaceColumn(merge.Changed, rows);
            }

            Run(GpuGrowing.ListNew, added, [added, before, Slot(merge.New), changed, keys]);
        }
    }

    IEnumerable<int> Copies(int[] from, int[] to) => from.Zip(to, (a, b) => new[] { Slot(a), Slot(b), WordsPerRow(a) }).SelectMany(c => c);

    /// <summary>Copies the outputs to the result, one after another, if they fit there together.</summary>
    void PublishOutputs()
    {
        ReleaseFinished();
        var before = NewCount();
        var works = new List<(GpuOutput Output, int Words, int Before)>();
        foreach (var output in outputs.Where(o => !o.IsNumbers))
        {
            var words = Scaled(output.Rows, output.WordsPerRow);
            works.Add((output, words, before));
            var after = NewCount();
            Add(Step.Add, after, before, words);
            before = after;
        }

        Add(Step.Publish, before, ResultRoom);
        foreach (var (output, words, start) in works) Run(GpuCommands.Publish, words, [words, output.Slot, start]);
    }
}
