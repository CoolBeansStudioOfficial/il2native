using System.Numerics;
using Canopy.Parallel;

namespace Canopy.WebGpu;

/// <summary>
/// Runs of a program on one device, and the recordings of programs that are kept. Nothing about what a program needs is kept: that comes from
/// the input and the options.
/// </summary>
sealed partial class GpuSession
{
    /// <summary>The fewest words that are kept ready for the outputs, if the allowance has them.</summary>
    const long FewestResults = 1 << 16;

    /// <summary>
    /// What a run gets after one without room, if the host allows it: several times what that one knew to be needed, and no fewer
    /// words than this. A card clears what it is asked for, which takes seconds for some gigabytes.
    /// </summary>
    const long Margin = 4, AfterLack = 1 << 28;

    /// <summary>How many times as many rounds a program is given after a run that had too few.</summary>
    const int MoreRounds = 8;

    /// <summary>What every browser provides, in bytes.</summary>
    const long UsualRoom = 128 << 20;

    /// <summary>The least room for a run, in words, and how much a new program gets for each word of its input.</summary>
    const long LeastRoom = 1 << 22, FirstGuess = 8;

    /// <summary>
    /// How many steps the kept recordings may have together. A program has a recording for inputs of about the same size and
    /// for each number of rounds, and each step of one takes some memory that nobody sees.
    /// </summary>
    const int MostSteps = 1 << 14;

    sealed record Prepared(GpuRecording Recording, Loaded Kernels)
    {
        public long LastUse { get; set; }
    }

    long uses;

    readonly Dictionary<(ParallelProgram, bool, string, int, int, GpuBounds, int), Prepared> programs = [];

    /// <summary>How often the last run gave work to the card, and how often it waited for the card.</summary>
    public int Submissions { get; private set; }

    /// <summary>For tests: how long each column of the last run's outputs says it is, in words.</summary>
    public Dictionary<int, long> OutputSizes { get; } = [];

    /// <summary>For tests: how many rows the last run that finished its passes grouped by a table.</summary>
    internal long RowsByTable { get; private set; }

    public int Waits { get; private set; }

    /// <summary>The bytes that the last attempt asked the card for.</summary>
    public ulong Asked { get; private set; }

    // A driver gives up on a submission that takes too long, mostly after 2 s, and the device is then lost. So a long run is
    // recorded once and given to the queue in several submissions, with one wait after the last. No submission has more dispatches
    // than are taken to be done in what it may take, as if each dispatch went over every row of the longest input. One piece is
    // always ahead on the card, and as each before it is done, one that took over half of what it may halves the next, and one
    // that took under a quarter lets it grow back, but not beyond what is taken for safe: rounds recorded ahead that have nothing
    // to do are quick and would make the rest look so. A dispatch is not cut: one that alone takes longer than the driver allows
    // still loses the device.

    /// <summary>What a submission is meant to take. A quarter of what the driver allows.</summary>
    public double SecondsPerSubmission { get; set; } = UsualSecondsPerSubmission;

    public const double UsualSecondsPerSubmission = 0.5;

    /// <summary>
    /// What a dispatch is taken to need if nothing is known of its program, and what each row of the longest input adds. Both are
    /// four times what was measured on the slowest card here, an AMD integrated one: 7.5 us for each of 398 dispatches over little
    /// data, and 0.7 ns for each row of the longest input of the strong groups of 900,000 links.
    /// </summary>
    const double UnknownDispatch = 30e-6, UnknownRow = 2.8e-9;

    /// <summary>
    /// The same for each row on a chip that shares the processor's memory, which is what was measured on an AMD one through D3D12,
    /// where the longest dispatch of a join with four matches a row, one dispatch to a submission, took 0.009 s for 1 million rows of
    /// each input, 0.044 s for 3 million, 0.20 s for 5 million and 1.45 s for 10 million, 36 ns for each of 40 million pairs. With
    /// 2.8 ns several of the longest went in one submission, which Windows ended after 2 s. So few dispatches go together, of 10
    /// million rows one, until a submission of the run has shown what they take.
    /// </summary>
    const double IntegratedRow = 36e-9;

    /// <summary>What a dispatch of a program that nothing is known of is taken to need.</summary>
    internal static double Assumed(double rows, bool isIntegrated) => UnknownDispatch + rows * (isIntegrated ? IntegratedRow : UnknownRow);


    /// <summary>How many dispatches the submissions of the run that is going on have at most.</summary>
    int dispatchesEach;

    /// <summary>What a submission of the run that is going on is meant to take at most.</summary>
    double allowed;

    int DispatchesEach(double rows)
    {
        allowed = SecondsPerSubmission;
        return (int)Math.Clamp(allowed / Assumed(rows, api.IsIntegrated), 1, 1 << 24);
    }

    /// <summary>
    /// How many rounds are recorded of a loop that has no limit of its own, for an input of so many rows and nothing known of the program. Most
    /// take few, and a search over a mesh of n places some square root of n. A round without work takes about 5 us on an RTX 5070 Laptop:
    /// a search over 1 million links in a tree took 9.4 ms with 62 rounds recorded, 11.7 with 500, 27 with 4,000 and 82 with 16,000. So
    /// they are a quarter of that root, which adds about a tenth there, and a run that needs more says so.
    /// </summary>
    static int RoundsFor(double rows, GpuBounds bounds, int times) =>
        (int)Math.Min(MostRounds, Math.Max(bounds.FirstRounds, bounds.FirstRounds / 256.0 * Math.Sqrt(rows)) * times);

    /// <summary>The most rounds that are recorded, however many a run asks for: each takes some of the host's memory.</summary>
    const int MostRounds = 1 << 20;

    /// <summary>For tests: what the card has, as if it had no more.</summary>
    public ulong MostBytes { get; set; } = ulong.MaxValue;

    /// <summary>Whether the run that is going on reads back how much each of its dispatches had to do.</summary>
    bool learnsIdle;

    /// <summary>Whether the run that is going on takes the time of each rule.</summary>
    bool isTimedByRule;

    /// <param name="size">The most rows that a table of the input may have.</param>
    /// <param name="tried">What is known of its rounds.</param>
    async ValueTask<Prepared> Prepare(ParallelProgram program, bool capture, long size, Tried tried, long room, GpuBounds bounds)
    {
        // Runs of about the same size have the same recording.
        var doublings = BitOperations.Log2((ulong)size) + 1;
        var most = RoundsFor(Math.Pow(2, doublings), bounds, tried.Rounds);
        var windows = WindowsOf(room);
        room = (long)BitOperations.RoundUpToPowerOf2((ulong)room);
        var key = (program, capture, string.Join(' ', tried.Taken.Append(most)) + (tried.IsLarge ? "|large" : "") + (tried.Idle is null ? "" : $"|{tried.Steady}|{string.Join(' ', tried.Idle)}"), doublings, BitOperations.Log2((ulong)room), bounds, windows);
        uses++;
        if (programs.TryGetValue(key, out var known))
        {
            known.LastUse = uses;
            return known;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        // The longest input is below two to the doublings. A kernel over so many rows that it is taken to need over a second goes in
        // parts of a quarter of one.
        var assumed = Assumed(Math.Pow(2, doublings), api.IsIntegrated);
        var parts = bounds.Parts > 0 ? bounds.Parts : assumed <= 1 ? 1 : (int)Math.Ceiling(assumed / 0.25);
        GpuRecording Recorded(IReadOnlyList<int>? idle) => new(program.WebGpuSchedule, program.WebGpu, capture, (int)alignment, room, tried.Taken, most, doublings, bounds, !hasSubgroups ? GpuCommands.NarrowDigits : api.SweepsDigits ? api.HasWideSubgroups ? GpuCommands.SweptDigitsWide : GpuCommands.SweptDigits : GpuCommands.WideDigits, parts, idle, api.MayBeSlow, tried.IsLarge);

        // Another amount of memory may call for other dispatches, and then nothing is known of them.
        var recording = Recorded(tried.Idle);
        if (tried.Idle is not null && recording.Steady.Count != tried.Steady) recording = Recorded(null);
        while (programs.Count > 0 && programs.Values.Sum(p => p.Recording.Steps.Count) + recording.Steps.Count > MostSteps)
        {
            var oldest = programs.MinBy(p => p.Value.LastUse);
            programs.Remove(oldest.Key);
            Drop(oldest.Value.Kernels);
            var other = oldest.Key.Item1;
            if (ReferenceEquals(other, program) || programs.Keys.Any(k => ReferenceEquals(k.Item1, other))) continue;

            // Nothing of that program is left, so its kernels go too.
            Forget(other);

        }

        var made = programs[key] = new(recording, await Make(program, recording, windows)) { LastUse = uses };
        Preparing += System.Diagnostics.Stopwatch.GetElapsedTime(started);
        return made;
    }

    string WhyOneWindow =>
        seesWindows == false ? $" On this card a run has at most {4L << windowBits} bytes: its driver computed a kernel wrong that saw more through several bindings." : "";

    /// <summary>The most words that this card can give a run's tables, whatever the host allows.</summary>
    long MostOfCard => seesWindows == false ? Math.Min(mostWords, 1L << windowBits) : mostWords;

    /// <summary>A run without room. If it needs more than the card has, it says so, and that another run would end the same way.</summary>
    /// <param name="words">What is known to be needed, in words.</param>
    DeviceResult NoRoom(string what, long words, long needed, IReadOnlyList<RuleCost> costs, bool isBeyond = false)
    {
        isBeyond |= words > MostOfCard;
        var advice = isBeyond ? " This device cannot hold the run, and another run on it would not either." : "";
        return new(RunStatus.NeedsMoreRoom, $"{what}{advice}{WhyOneWindow}", needed, costs) { IsBeyondDevice = isBeyond };
    }

    /// <summary>
    /// One submission and one wait. What a run lacks of memory or rounds ends it, and it says what it needs as far as it knows, with the
    /// options that let the next one fit.
    /// </summary>
    public async ValueTask<DeviceResult> RunAsync(ParallelProgram program, InputColumns input, RunOptions options, GpuBounds bounds, Action? afterSubmit)
    {
        (Submissions, Waits, MostDispatches, longestSeconds, isTimedByRule) = (0, 0, 0, 0, options.TimeRules);
        var schedule = program.WebGpuSchedule;
        var longest = input.Tables.Select(t => t.Rows).Append(input.Bytes?.Length ?? 0).Max();
        var words = WordsOf(schedule, input);
        var allowed = Math.Min((options.Memory ?? UsualRoom) / 4, mostWords);
        var tried = options.Tried;
        var size = Math.Max(options.InputSize ?? longest, 1);

        // After a run that lacked memory comes one with several times what it knew to be needed, and much in any case, because
        // nobody knows what lies beyond the first table that had no place, and a run that starts over costs more than memory held
        // for a moment. A second one in a row gets all that the host allows. A card that has refused is not asked for that much.
        var guess = tried.Lacks > 0
            ? tried.Lacks > 1 ? allowed : Math.Max(Margin * (tried.Needed / 4), tried.Refused == long.MaxValue ? AfterLack : LeastRoom)
            : options.StartingMemory is { } known ? Math.Max(LeastRoom, Math.Max(words, tried.After(known) / 4))
            : Math.Max(LeastRoom, Math.Max(words, 1) * FirstGuess);
        if (WindowsOf(Math.Min(allowed, guess)) > 1 && !await SeesWindows()) allowed = Math.Min(allowed, 1L << windowBits);
        if (words > allowed) return NoRoom($"The input alone needs {words * 4} bytes.", words, words * 4, []);
        var room = Math.Min(guess, allowed);
        if (tried.IsSearching)
        {
            if (tried.MostToAsk(words * 4) is not { } asking)
                return NoRoom($"The card refused {tried.Refused} bytes, and a run of {tried.Had} had too few.", Math.Max(tried.Needed / 4, words), Math.Max(tried.Needed, words * 4), [], isBeyond: true);
            room = Math.Min(room, Math.Max(asking / 4, words));
        }

        // A card cannot say how much a copy takes, so how much of the outputs is read back is decided now. All of them have their
        // place among the tables, so as much as those have is always enough. Once a run has shown how large they are, it is less, with
        // a little to spare for an answer that grows. Every word of it is copied, so not much.
        var largest = (long)Math.Min(api.MaxBinding, api.MaxBufferSize / 2) / 4;
        var expected = tried.Answer / 4;
        var given = expected > 0 ? Math.Min(Math.Max(expected + expected / 16, FewestResults), Math.Max(room, expected))
            : tried.Lacks > 0 ? Math.Min(room, Math.Max(UsualRoom / 2, 4 * words))
            : room;

        given = Math.Max(Math.Min(given, largest), 1);
        var prepared = await Prepare(program, options.Capture, size, tried, room, bounds);
        var recording = prepared.Recording;

        learnsIdle = !tried.IsIdleWrong && (tried.Idle is null || recording.Steady.Count != tried.Steady);
        var initial = new uint[recording.StateSize];
        PlaceInputs(schedule, recording, input, initial);
        initial[GpuState.Room] = (uint)room;
        initial[recording.Allowed] = (uint)allowed;
        initial[recording.ResultRoom] = (uint)given;
        var rows = (double)Math.Max(longest, 1);
        dispatchesEach = DispatchesEach(rows);
        return await Execute(prepared, schedule, input, initial, room, given, afterSubmit,
            (answers, passes) => Finish(program, options, prepared, initial.Length, room, allowed, given, answers, passes));
    }

    /// <summary>Takes what a run left behind: the state, when passes began and ended, and the outputs.</summary>
    unsafe DeviceResult Finish(ParallelProgram program, RunOptions options, Prepared prepared, int stateWords, long room, long allowed, long given, nint answers, IReadOnlyList<int> passes)
    {
        var tried = options.Tried;
        var (schedule, recording) = (program.WebGpuSchedule, prepared.Recording);
        var bytes = (byte*)answers;
        var stateBytes = StateBytes(stateWords);
        var final = new ReadOnlySpan<uint>(bytes, stateWords);
        var times = new ReadOnlySpan<ulong>(bytes + stateBytes, passes.Count * 2);
        var outputs = bytes + stateBytes + MostPasses * 16;
        var costs = Costs(schedule, final, passes, times);
        OutputSizes.Clear();
        foreach (var output in recording.Outputs) OutputSizes[output.Column] = final[recording.Slot(output.Column) + 1];
        RowsByTable = 0;
        foreach (var at in recording.ByTable) RowsByTable += final[at];

        // A run that stopped short took time too.
        var computation = times.Length > 0 && times[^1] > times[0] ? TimeSpan.FromMicroseconds((times[^1] - times[0]) / 1000.0) : default;
        if (final[GpuState.Failure] == GpuState.NoRoom)
        {
            // What is needed is known up to the table that had no place. What comes after it, nobody has counted.
            var lacking = (long)final[GpuState.Detail];
            return NoRoom($"The run needs at least {lacking * 4} bytes, and had {room * 4} for its tables.", lacking, lacking * 4, costs) with
            {
                Computation = computation,
                Next = room < allowed && lacking <= MostOfCard ? options with { Tried = tried.Lacking(room * 4, lacking * 4) } : null,
            };
        }

        var most = (long)final[GpuState.Most];
        if (final[GpuState.Failure] == GpuState.Broken)
            return new(RunStatus.Defect, recording.Promises[(int)final[GpuState.Detail]], most * 4, costs) { Computation = computation };
        if (final[GpuState.Failure] == GpuState.NoRounds && recording.IsBeyond((int)final[GpuState.Detail] - 1))
            return new(RunStatus.NeedsMoreRounds, "A join has more pairs than one submission may look at on a card that can be slow. A run with the options of this result's Next has several.", most * 4, costs)
            {
                Computation = computation,
                Next = options with { Tried = tried with { Idle = null, IsLarge = true } },
            };
        if (final[GpuState.Failure] == GpuState.NoRounds && final[GpuState.Detail] != 0)
            return new(RunStatus.NeedsMoreRounds, "Something has rows that had none in the runs before, and was not recorded. A run with the options of this result's Next has all of it.", most * 4, costs)
            {
                Computation = computation,
                Next = options with { Tried = tried with { Idle = null, IsIdleWrong = true } },
            };
        if (final[GpuState.Failure] == GpuState.NoRounds)
        {
            // If a loop had fewer because a run before took fewer, the next has as many as the input's size calls for, and otherwise many times
            // as many, so that one more run is mostly enough: nobody can know how many a repeat still has ahead.
            var wasShort = tried.Taken.Any(rounds => rounds < recording.MostRounds);
            return new(RunStatus.NeedsMoreRounds, "A repeat was not finished within its recorded rounds. A run with the options of this result's Next has more.", most * 4, costs)
            {
                Computation = computation,
                Next = wasShort ? options with { Tried = tried with { Taken = [] } }
                    : recording.MostRounds < MostRounds ? options with { Tried = tried with { Taken = [], Rounds = tried.Rounds * MoreRounds } }
                    : null,
            };
        }

        var size = 0L;
        foreach (var output in recording.Outputs.Where(o => !o.IsNumbers)) size += (long)final[output.Rows] * output.WordsPerRow;
        var taken = new int[recording.LoopRounds.Count];
        for (var i = 0; i < taken.Length; i++)
        {
            var (counter, standsFor) = recording.LoopRounds[i];
            taken[i] = counter < 0 ? standsFor : standsFor == 0 ? (int)Math.Min(final[counter], 1) : Math.Min(RoundsAfter((int)final[counter] * standsFor), recording.MostRounds);
        }

        var idle = tried.IsIdleWrong ? null : tried.Idle;
        if (learnsIdle)
        {
            var amounts = new ReadOnlySpan<uint>(outputs + given * 4, recording.Works * 3);
            var none = new List<int>();
            for (var i = 0; i < recording.Steady.Count; i++)
                if (amounts[3 * recording.Steady[i]] == 0) none.Add(i);
            idle = none;
        }

        var next = options with { StartingMemory = most * 4, Tried = tried.Finishing(room * 4, size * 4) with { Rounds = tried.Rounds, Taken = taken, Idle = idle, Steady = recording.Steady.Count, IsIdleWrong = tried.IsIdleWrong, IsLarge = tried.IsLarge } };
        if (final[GpuState.Published] == 0)
        {
            var isTooLong = size > (long)Math.Min(api.MaxBinding, api.MaxBufferSize / 2) / 4;
            return NoRoom($"The answer takes {size * 4} bytes, more than was kept ready to read it back.", most, most * 4, costs, isTooLong) with { Computation = computation, Next = isTooLong ? null : next };
        }

        var done = new DeviceResult(RunStatus.Done, null, most * 4, costs) { Computation = computation, Next = next };
        return Given(schedule, options, done, Outputs(schedule, recording, final, (nint)outputs));
    }

    /// <summary>A finished result with the columns that were asked for.</summary>
    static DeviceResult Given(Schedule schedule, RunOptions options, DeviceResult done, Dictionary<int, Array> columns) => done with
    {
        Facts = [.. schedule.Facts.Select(f => f.IsOutput || options.Capture ? f.Columns.Select(c => columns[c]).ToArray() : null)],
        Unknown = [.. schedule.Facts.Select(f => f.UnknownRows != 0 && (f.IsOutput || options.Capture) ? f.Unknown.Select(c => columns[c]).ToArray() : null)],
        Written = schedule.Rules.Where(r => r.Bytes >= 0).ToDictionary(r => r.Name, r => (byte[])columns[r.Bytes]),
    };

    /// <summary>
    /// How many rounds to record after a run that took so many. Rounds without work still take a little time each. There are
    /// some to spare, and only a few different numbers, because each needs a recording of its own.
    /// </summary>
    static int RoundsAfter(int taken)
    {
        var needed = taken + taken / 8 + 2;
        var power = (int)BitOperations.RoundUpToPowerOf2((uint)needed);
        return needed <= power / 2 + power / 4 ? power / 2 + power / 4 : power;
    }

    /// <summary>Says in the state where the inputs will be: one after another from the start of the heap.</summary>
    static void PlaceInputs(Schedule schedule, GpuRecording recording, InputColumns input, uint[] state)
    {
        var next = 0L;
        var placed = 0;
        var position = 0;
        state[GpuState.Places] = (uint)recording.PlacesStart;
        state[GpuRecording.Rows(Schedule.One)] = 1;
        foreach (var table in schedule.Inputs)
        {
            var isBytes = schedule.Columns[table.Columns[0]] == 'b';
            var rows = isBytes ? input.Bytes?.Length ?? 0 : input.Tables[position++].Rows;
            state[GpuRecording.Rows(table.Rows)] = (uint)rows;
            foreach (var column in table.Columns)
            {
                var size = isBytes ? (schedule.BytesWithTexts(rows) + 3L) / 4 : schedule.Columns[column] == 's' ? (rows + 3L) / 4 : schedule.Columns[column] == 'w' ? 2L * rows : rows;
                if (size == 0) continue;
                state[recording.Slot(column)] = (uint)next;
                state[recording.Slot(column) + 1] = (uint)size;
                var place = recording.PlacesStart + GpuState.WordsPerPlace * placed++;
                // Each column begins at a multiple of four words, which kernels that read four at a time need.
                var taken = (size + 3) & ~3L;
                (state[place], state[place + 1], state[place + 2]) = ((uint)recording.Slot(column), (uint)next, (uint)taken);
                next += taken;
            }
        }

        state[GpuState.Placed] = (uint)placed;
        state[GpuState.Used] = state[GpuState.Most] = (uint)next;
    }

    static long WordsOf(Schedule schedule, InputColumns input) =>
        input.Tables.Sum(t => Enumerable.Range(0, t.Count).Sum(i => (t[i] is long[] ? 2L * t.Rows : t[i] is byte[] ? (t.Rows + 3L) / 4 : t.Rows) + 3 & ~3L))
        + ((schedule.BytesWithTexts(input.Bytes?.Length ?? 0) + 3L) / 4 + 3 & ~3L);

    /// <summary>The columns of the outputs, which follow one another.</summary>
    static unsafe Dictionary<int, Array> Outputs(Schedule schedule, GpuRecording recording, ReadOnlySpan<uint> state, nint start)
    {
        var bytes = (byte*)start;
        var sizes = schedule.Rules.Where(r => r.Bytes >= 0).ToDictionary(r => r.Bytes, r => GpuRecording.Rows(r.Rows));
        var columns = new Dictionary<int, Array>();
        var at = 0L;
        foreach (var output in recording.Outputs)
        {
            var rows = (int)state[output.Rows];
            if (output.IsNumbers)
            {
                columns[output.Column] = Numbered(rows);
                continue;
            }

            columns[output.Column] = sizes.TryGetValue(output.Column, out var size) ? Copied<byte>(bytes + at, (int)state[size])
                : output.WordsPerRow == 2 ? Copied<long>(bytes + at, rows)
                : Copied<int>(bytes + at, rows);
            at += (long)rows * output.WordsPerRow * 4;
        }

        return columns;
    }

    /// <summary>An array of what the card gave. Fresh memory costs the most, so several cores share a large one.</summary>
    internal static unsafe T[] Copied<T>(byte* from, int length) where T : unmanaged
    {
        const int Part = 1 << 20;
        var array = GC.AllocateUninitializedArray<T>(length);
        var parts = (int)(((long)length * sizeof(T) + Part - 1) / Part);
        if (parts <= 2 || Environment.ProcessorCount == 1)
        {
            new ReadOnlySpan<T>(from, length).CopyTo(array);
            return array;
        }

        System.Threading.Tasks.Parallel.For(0, parts, part =>
        {
            var (first, end) = ((int)((long)length * part / parts), (int)((long)length * (part + 1) / parts));
            new ReadOnlySpan<T>((T*)from + first, end - first).CopyTo(array.AsSpan(first));
        });
        return array;
    }

    /// <summary>The numbers of so many rows. Several cores write many.</summary>
    internal static int[] Numbered(int length)
    {
        const int Part = 1 << 18;
        var array = GC.AllocateUninitializedArray<int>(length);
        var parts = length / Part;
        if (parts <= 2 || Environment.ProcessorCount == 1) Write(0, length);
        else System.Threading.Tasks.Parallel.For(0, parts, part => Write((int)((long)length * part / parts), (int)((long)length * (part + 1) / parts)));
        return array;

        void Write(int from, int to)
        {
            var i = from;
            for (; i <= to - Vector<int>.Count; i += Vector<int>.Count) (new Vector<int>(i) + Vector<int>.Indices).CopyTo(array, i);
            for (; i < to; i++) array[i] = i;
        }
    }

    static IReadOnlyList<RuleCost> Costs(Schedule schedule, ReadOnlySpan<uint> state, IReadOnlyList<int> passes, ReadOnlySpan<ulong> times)
    {
        var spent = new long[schedule.Rules.Count];
        for (var i = 0; i < passes.Count; i++)
            if (passes[i] >= 0 && times[2 * i + 1] > times[2 * i])
                spent[passes[i]] += (long)(times[2 * i + 1] - times[2 * i]);
        var costs = new List<RuleCost>();
        for (var i = 0; i < spent.Length; i++)
        {
            var rule = schedule.Rules[i];
            costs.Add(rule.Cost(rule.Rows < 0 ? -1 : state[GpuRecording.Rows(rule.Rows)], (int)state[GpuRecording.Rows(rule.Rounds)], TimeSpan.FromMicroseconds(spent[i] / 1000.0)));
        }

        return costs;
    }
}
