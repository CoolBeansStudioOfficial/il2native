using System.Numerics;
using Canopy.Parallel;

namespace Canopy.WebGpu;

/// <summary>
/// Runs of a program on one device: recordings of programs, and what was learned of how much memory and how many rounds they
/// need.
/// </summary>
sealed partial class GpuSession
{
    readonly int firstRounds;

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

    /// <summary>
    /// The programs whose last runs had too little memory: how many words the latest of them knew to be needed, and how many
    /// there were in a row.
    /// </summary>
    readonly Dictionary<ParallelProgram, (long Words, int Runs, long Had)> lacked = [];

    /// <summary>How many words the outputs of the last run that finished had, and its input.</summary>
    readonly Dictionary<(ParallelProgram, bool), (long Words, long Input)> answered = [];

    /// <summary>How many rounds to record of each loop of a program, if a run has shown it.</summary>
    readonly Dictionary<ParallelProgram, int[]> rounds = [];

    /// <summary>The most rounds that a program may have without the host being asked. Fewer are recorded once it is known how many it takes.</summary>
    readonly Dictionary<ParallelProgram, int> granted = [];

    /// <summary>How many words of memory a program took for each word of its input.</summary>
    readonly Dictionary<ParallelProgram, double> learned = [];

    /// <summary>The fewest bytes that the card has refused, as far as its device remembers.</summary>
    public ulong Refused { get; set; } = ulong.MaxValue;

    /// <summary>How many refusals the device has had since a run was done.</summary>
    public int Refusing { get; set; }

    /// <summary>Whether the last run was said to be beyond the card because nothing was left to try.</summary>
    public bool SearchEnded { get; private set; }

    /// <summary>Takes over what a session that was given up had learned: that is about programs, not about its memory.</summary>
    public void Take(GpuSession from)
    {
        foreach (var (program, value) in from.learned) learned.TryAdd(program, value);
        foreach (var (program, value) in from.lacked) lacked.TryAdd(program, value);
        foreach (var (program, value) in from.answered) answered.TryAdd(program, value);
        foreach (var (program, value) in from.rounds) rounds.TryAdd(program, value);
        foreach (var (program, value) in from.granted) granted.TryAdd(program, value);
        foreach (var (program, value) in from.paces) paces.TryAdd(program, value);
    }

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
    // than are taken to be done in what it may take. For a program that nothing is known of, that is if each dispatch went over
    // every row of the longest input. Once it has run, it is what its slowest submission took for each of its dispatches, and
    // a submission of it may take twice as long, half of what the driver allows, because that is measured. The slowest
    // one, because rounds recorded ahead that have nothing to do are quick and would make the rest look so: a submission of
    // them must not lengthen the next run's. One piece is always ahead on the card, and as each before it is done, one that
    // took over half of what it may halves the next, and one that took under a quarter lets it grow back. A dispatch is not
    // cut: one that alone takes longer than the driver allows still loses the device, and so may a run whose input makes its
    // dispatches several times as long as those of the run before, for rows that are no more.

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

    /// <summary>
    /// In how many dispatches at most the kernels of rules run, and how many groups of rows one of them takes at least: what takes
    /// a quarter of a second.
    /// <para>
    /// A kernel may have far more rows than any input, as one over what a join made does, and only a preparation knows how many,
    /// but never more than the run's heap has words. So on a chip that shares the processor's memory, where so many rows would take
    /// over a second, such a kernel may run in up to eight parts, and one of rows too few for that takes them all in the first. A
    /// run with a small heap has no parts to pay for: an AMD chip took 2.5 ms for a program of many small kernels, 9 ms with eight
    /// parts to each and 16 ms with each part in a submission of its own. A card of its own is some ten times as fast, and cuts only
    /// where the longest input, which is below two to the doublings, already calls for it.
    /// </para>
    /// </summary>
    internal static (int Parts, int LeastGroups) Cutting(int doublings, long words, bool isIntegrated)
    {
        var parts = Parts(Math.Pow(2, doublings));
        if (isIntegrated) parts = Math.Max(parts, Math.Min(8, Parts(words)));
        return (parts, (int)(0.25 / (isIntegrated ? IntegratedRow : UnknownRow) / 64));

        int Parts(double rows) => Assumed(rows, isIntegrated) is var seconds && seconds <= 1 ? 1 : (int)Math.Ceiling(seconds / 0.25);
    }

    /// <summary>What a dispatch of a program that nothing is known of is taken to need.</summary>
    internal static double Assumed(double rows, bool isIntegrated) => UnknownDispatch + rows * (isIntegrated ? IntegratedRow : UnknownRow);

    /// <summary>
    /// What a submission takes besides its dispatches, which is not to be counted as theirs, and the least that a dispatch is taken
    /// to need, however quick the ones before were.
    /// </summary>
    const double SubmissionItself = 2e-3, LeastDispatch = 10e-6;

    /// <summary>What the last run of a program had as its longest input, and what a dispatch of its slowest submission took.</summary>
    readonly Dictionary<ParallelProgram, (double Rows, double Seconds)> paces = [];

    /// <summary>How many dispatches the submissions of the run that is going on have at most.</summary>
    int dispatchesEach;

    /// <summary>What a submission of the run that is going on is meant to take at most.</summary>
    double allowed;

    int DispatchesEach(ParallelProgram program, double rows)
    {
        var isKnown = paces.TryGetValue(program, out var last);
        var each = isKnown ? Math.Max(LeastDispatch, last.Seconds * Math.Max(1, rows / Math.Max(1, last.Rows))) : Assumed(rows, api.IsIntegrated);
        allowed = isKnown ? 2 * SecondsPerSubmission : SecondsPerSubmission;
        return (int)Math.Clamp(allowed / each, 1, 1 << 24);
    }

    /// <summary>For tests: what the card has, as if it had no more.</summary>
    public ulong MostBytes { get; set; } = ulong.MaxValue;

    /// <summary>Whether the run that is going on takes the time of each rule.</summary>
    bool isTimedByRule;

    async ValueTask<Prepared> Prepare(ParallelProgram program, bool capture, int longest, long room, GpuBounds bounds)
    {
        var (recorded, most) = (rounds.GetValueOrDefault(program, []), granted.GetValueOrDefault(program, firstRounds));

        // Runs of about the same size have the same recording.
        var doublings = BitOperations.Log2((uint)longest) + 1;
        var windows = WindowsOf(room);
        room = (long)BitOperations.RoundUpToPowerOf2((ulong)room);
        var key = (program, capture, string.Join(' ', recorded.Append(most)), doublings, BitOperations.Log2((ulong)room), bounds, windows);
        uses++;
        if (programs.TryGetValue(key, out var known))
        {
            known.LastUse = uses;
            return known;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var (parts, leastInPart) = bounds.Parts > 0 ? (bounds.Parts, 0) : Cutting(doublings, room, api.IsIntegrated);
        var recording = new GpuRecording(program.WebGpuSchedule, capture, (int)alignment, room, recorded, most, doublings, bounds, !hasSubgroups ? GpuCommands.NarrowDigits : api.SweepsDigits ? GpuCommands.SweptDigits : GpuCommands.WideDigits, parts, leastInPart);
        while (programs.Count > 0 && programs.Values.Sum(p => p.Recording.Steps.Count) + recording.Steps.Count > MostSteps)
        {
            var oldest = programs.MinBy(p => p.Value.LastUse);
            programs.Remove(oldest.Key);
            Drop(oldest.Value.Kernels);
            var other = oldest.Key.Item1;
            if (ReferenceEquals(other, program) || programs.Keys.Any(k => ReferenceEquals(k.Item1, other))) continue;

            // Nothing of that program is left, so its kernels go too, and what was learned of it.
            Forget(other);
            foreach (var isCaptured in (bool[])[false, true]) answered.Remove((other, isCaptured));
            rounds.Remove(other);
            granted.Remove(other);
            learned.Remove(other);
            lacked.Remove(other);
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
    /// One submission and one wait. What a run lacks of memory or rounds ends it, and it says what it needs as far as it knows.
    /// What is learned here lets the next one fit.
    /// </summary>
    public async ValueTask<DeviceResult> RunAsync(ParallelProgram program, InputColumns input, RunOptions options, GpuBounds bounds, Action? afterSubmit)
    {
        (Submissions, Waits, MostDispatches, longestSeconds, slowestDispatch, isTimedByRule) = (0, 0, 0, 0, 0, options.TimeRules);
        var schedule = program.WebGpuSchedule;
        var longest = input.Tables.Select(t => t.Rows).Append(input.Bytes?.Length ?? 0).Max();
        var words = WordsOf(schedule, input);
        var allowed = Math.Min((options.Memory ?? UsualRoom) / 4, mostWords);

        // After a run that lacked memory comes one with several times what it knew to be needed, and much in any case, because
        // nobody knows what lies beyond the first table that had no place, and a run that starts over costs more than memory held
        // for a moment. A second one in a row gets all that the host allows. A card that has refused is not asked for that much.
        var guess = lacked.TryGetValue(program, out var lack)
            ? lack.Runs > 1 ? allowed : Math.Max(Margin * lack.Words, Refused == ulong.MaxValue ? AfterLack : LeastRoom)
            : options.StartingMemory is { } known ? Math.Max(LeastRoom, Math.Max(words, (known + known / 4) / 4))
            : Math.Max(LeastRoom, (long)(Math.Max(words, 1) * learned.GetValueOrDefault(program, FirstGuess)));
        if (WindowsOf(Math.Min(allowed, guess)) > 1 && !await SeesWindows()) allowed = Math.Min(allowed, 1L << windowBits);
        if (words > allowed) return NoRoom($"The input alone needs {words * 4} bytes.", words, words * 4, []);
        var room = Math.Min(guess, allowed);
        // One refusal may be only that the card was full for a moment: a program that has not lacked memory asks the same again. A search
        // for what the card holds begins after a lack, or after a second refusal.
        SearchEnded = false;
        if (Refused != ulong.MaxValue && (lacked.ContainsKey(program) || Refusing > 1))
        {
            var before = lacked.GetValueOrDefault(program);
            var had = before.Had * 4;
            if (Refusals.MostToAsk((long)Refused, had, Math.Max(before.Words, words) * 4) is not { } asking)
            {
                SearchEnded = true;
                return NoRoom($"The card refused {Refused} bytes, and a run of {had} had too few.", Math.Max(before.Words, words), Math.Max(before.Words, words) * 4, [], isBeyond: true);
            }
            room = Math.Min(room, Math.Max(asking / 4, words));
        }


        // A card cannot say how much a copy takes, so how much of the outputs is read back is decided now. All of them have their
        // place among the tables, so as much as those have is always enough. Once a run has shown how large they are, it is less.
        var largest = (long)Math.Min(api.MaxBinding, api.MaxBufferSize / 2) / 4;
        long given;
        if (answered.TryGetValue((program, options.Capture), out var last))
        {
            var expected = (long)(last.Words * Math.Max(1, words / (double)Math.Max(last.Input, 1)));
            // A little to spare for an answer that grows. Every word of it is copied, so not much.
            given = Math.Min(Math.Max(expected + expected / 16, FewestResults), Math.Max(room, expected));
        }
        else
        {
            given = lacked.ContainsKey(program) ? Math.Min(room, Math.Max(UsualRoom / 2, 4 * words)) : room;
        }

        given = Math.Max(Math.Min(given, largest), 1);
        var prepared = await Prepare(program, options.Capture, longest, room, bounds);
        var recording = prepared.Recording;

        var initial = new uint[recording.StateSize];
        PlaceInputs(schedule, recording, input, initial);
        initial[GpuState.Room] = (uint)room;
        initial[recording.Allowed] = (uint)allowed;
        initial[recording.ResultRoom] = (uint)given;
        var rows = (double)Math.Max(longest, 1);
        dispatchesEach = DispatchesEach(program, rows);
        var result = await Execute(prepared, schedule, input, initial, room, given, afterSubmit,
            (answers, passes) => Finish(program, options, prepared, initial.Length, words, room, answers, passes));
        paces[program] = (rows, slowestDispatch);
        return result;
    }

    /// <summary>Takes what a run left behind: the state, when passes began and ended, and the outputs.</summary>
    unsafe DeviceResult Finish(ParallelProgram program, RunOptions options, Prepared prepared, int stateWords, long words, long room, nint answers, IReadOnlyList<int> passes)
    {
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
            lacked[program] = (lacking, lacked.GetValueOrDefault(program).Runs + 1, room);
            return NoRoom($"The run needs at least {lacking * 4} bytes, and had {room * 4} for its tables.", lacking, lacking * 4, costs) with { Computation = computation };
        }

        var most = (long)final[GpuState.Most];
        if (final[GpuState.Failure] == GpuState.Broken)
            return new(RunStatus.Defect, recording.Promises[(int)final[GpuState.Detail]], most * 4, costs) { Computation = computation };
        if (final[GpuState.Failure] == GpuState.NoRounds)
        {
            // Loops may take more rounds than the last time without asking the host, up to what it has allowed. If one had fewer
            // than that, the next run has all of it, and otherwise many times as many, so that one more run is mostly enough:
            // rounds with no work cost almost nothing, and nobody can know how many a repeat still has ahead.
            var had = granted.GetValueOrDefault(program, firstRounds);
            if (!(rounds.Remove(program, out var recorded) && recorded.Any(r => r < had))) granted[program] = had * MoreRounds;
            return new(RunStatus.NeedsMoreRounds, $"A repeat was not finished within its recorded rounds. The next run has {granted.GetValueOrDefault(program, firstRounds)}.", most * 4, costs) { Computation = computation };
        }

        learned[program] = Math.Max(learned.GetValueOrDefault(program), most * 1.25 / Math.Max(words, 1));
        lacked.Remove(program);
        var enough = new int[recording.LoopRounds.Count];
        for (var i = 0; i < enough.Length; i++) enough[i] = Math.Min(RoundsFor((int)final[recording.LoopRounds[i].Count] * recording.LoopRounds[i].Times), granted.GetValueOrDefault(program, firstRounds));
        rounds[program] = enough;
        var size = 0L;
        foreach (var output in recording.Outputs) size += (long)final[output.Rows] * output.WordsPerRow;
        answered[(program, options.Capture)] = (size, words);
        if (final[GpuState.Published] == 0)
            return NoRoom($"The answer takes {size * 4} bytes, more than was kept ready to read it back.", most, most * 4, costs, size > (long)Math.Min(api.MaxBinding, api.MaxBufferSize / 2) / 4) with { Computation = computation };
        var done = new DeviceResult(RunStatus.Done, null, most * 4, costs) { Computation = computation };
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
    /// How many rounds to record when the last run took so many. Rounds without work still take a little time each. There are
    /// some to spare, and only a few different numbers, because each needs a recording of its own.
    /// </summary>
    static int RoundsFor(int taken)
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
