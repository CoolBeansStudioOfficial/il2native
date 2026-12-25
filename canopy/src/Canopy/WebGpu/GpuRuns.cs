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

    /// <summary>The fewest and the most words of outputs that come back with the submission itself.</summary>
    const uint FewestResults = 1 << 14;

    /// <summary>What every browser provides, in bytes.</summary>
    const long UsualRoom = 128 << 20;

    /// <summary>The least room for a run, in words, and how much a new program gets for each word of its input.</summary>
    const long LeastRoom = 1 << 22, FirstGuess = 8;

    /// <summary>
    /// How many steps the kept recordings may have together. A program has a recording for inputs of about the same size and
    /// for each number of rounds, and each step of one takes some memory that nobody sees.
    /// </summary>
    const int MostSteps = 1 << 14;

    sealed record Prepared(GpuRecording Recording, Loaded Kernels, uint Results)
    {
        public long LastUse { get; set; }
    }

    long uses;

    /// <summary>
    /// What an attempt came to: a result, or none if it has to be made again, and, of a finished one whose outputs did not come
    /// along, the state that says where they are.
    /// </summary>
    sealed record Attempt(DeviceResult? Result, uint[]? Fetch = null);

    readonly Dictionary<(ParallelProgram, bool, string, int, int, uint, int, int, int, int), Prepared> programs = [];
    readonly Dictionary<(ParallelProgram, bool), uint> results = [];

    /// <summary>How many rounds to record of each loop of a program, if a run has shown it.</summary>
    readonly Dictionary<ParallelProgram, int[]> rounds = [];

    /// <summary>The most rounds that a program may have without the host being asked. Fewer are recorded once it is known how many it takes.</summary>
    readonly Dictionary<ParallelProgram, int> granted = [];

    /// <summary>How many words of memory a program took for each word of its input.</summary>
    readonly Dictionary<ParallelProgram, double> learned = [];

    public int Submissions { get; private set; }

    /// <summary>The bytes that the last attempt asked the card for.</summary>
    public ulong Asked { get; private set; }

    /// <summary>For tests: what the card has, as if it had no more.</summary>
    public ulong MostBytes { get; set; } = ulong.MaxValue;

    /// <summary>Whether the run that is going on takes the time of each rule.</summary>
    bool isTimedByRule;

    /// <summary>For tests: how many rows the last run that finished its passes grouped by a table.</summary>
    internal long RowsByTable { get; private set; }

    async ValueTask<Prepared> Prepare(ParallelProgram program, bool capture, int longest, long room, int digitsFrom, int atOnceFrom, int tableFrom)
    {
        var (recorded, most) = (rounds.GetValueOrDefault(program, []), granted.GetValueOrDefault(program, firstRounds));

        // Runs of about the same size have the same recording.
        var doublings = BitOperations.Log2((uint)longest) + 1;
        var windows = WindowsOf(room);
        room = (long)BitOperations.RoundUpToPowerOf2((ulong)room);
        var given = results.GetValueOrDefault((program, capture), FewestResults);
        var key = (program, capture, string.Join(' ', recorded.Append(most)), doublings, BitOperations.Log2((ulong)room), given, digitsFrom, windows, atOnceFrom, tableFrom);
        uses++;
        if (programs.TryGetValue(key, out var known))
        {
            known.LastUse = uses;
            return known;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var recording = new GpuRecording(program.WebGpuSchedule, capture, (int)alignment, room, given, recorded, most, doublings, digitsFrom, hasSubgroups ? GpuCommands.WideDigits : GpuCommands.NarrowDigits, atOnceFrom, tableFrom);
        while (programs.Count > 0 && programs.Values.Sum(p => p.Recording.Steps.Count) + recording.Steps.Count > MostSteps)
        {
            var oldest = programs.MinBy(p => p.Value.LastUse);
            programs.Remove(oldest.Key);
            Drop(oldest.Value.Kernels);
            var other = oldest.Key.Item1;
            if (ReferenceEquals(other, program) || programs.Keys.Any(k => ReferenceEquals(k.Item1, other))) continue;

            // Nothing of that program is left, so its kernels go too, and what was learned of it.
            Forget(other);
            foreach (var isCaptured in (bool[])[false, true]) results.Remove((other, isCaptured));
            rounds.Remove(other);
            granted.Remove(other);
            learned.Remove(other);
        }

        var made = programs[key] = new(recording, await Make(program, recording, windows), given) { LastUse = uses };
        Preparing += System.Diagnostics.Stopwatch.GetElapsedTime(started);
        return made;
    }

    public async ValueTask<DeviceResult> RunAsync(ParallelProgram program, InputColumns input, RunOptions options, int digitsFrom, int atOnceFrom, int tableFrom, Action? afterSubmit)
    {
        (Submissions, isTimedByRule) = (0, options.TimeRules);

        // Again while only a guess of the memory or the rounds was too small, and not what the host allows. Such an attempt leaves
        // nothing behind.
        while (true)
            if (await Try(program, input, options, digitsFrom, atOnceFrom, tableFrom, afterSubmit) is { } result)
                return result;
    }

    string WhyOneWindow =>
        seesWindows == false ? $" On this card a run has at most {4L << windowBits} bytes: its driver computed a kernel wrong that saw more through several bindings." : "";

    async ValueTask<DeviceResult?> Try(ParallelProgram program, InputColumns input, RunOptions options, int digitsFrom, int atOnceFrom, int tableFrom, Action? afterSubmit)
    {
        var schedule = program.WebGpuSchedule;
        var longest = input.Tables.Select(t => t.Rows).Append(input.Bytes?.Length ?? 0).Max();
        var words = WordsOf(schedule, input);
        var allowed = Math.Min((options.Memory ?? UsualRoom) / 4, mostWords);
        var room = Math.Min(
            allowed,
            Math.Max(LeastRoom, (long)(Math.Max(words, 1) * learned.GetValueOrDefault(program, FirstGuess))));
        if (WindowsOf(room) > 1 && !await SeesWindows())
        {
            allowed = Math.Min(allowed, 1L << windowBits);
            room = Math.Min(room, allowed);
        }

        if (words > room) return new(RunStatus.NeedsMoreRoom, $"The input alone needs {words * 4} bytes.{WhyOneWindow}", words * 4, []);
        var prepared = await Prepare(program, options.Capture, longest, room, digitsFrom, atOnceFrom, tableFrom);
        var recording = prepared.Recording;

        var initial = new uint[recording.StateSize];
        PlaceInputs(schedule, recording, input, initial);
        initial[GpuState.Room] = (uint)room;
        initial[recording.Allowed] = (uint)allowed;

        var attempt = await Execute(prepared, schedule, input, initial, room, afterSubmit,
            (answers, passes) => Finish(program, options, prepared, initial.Length, words, room, allowed, answers, passes));
        if (attempt.Fetch is not { } final) return attempt.Result;
        return Given(schedule, options, attempt.Result!, await Fetch(schedule, recording, final));
    }

    /// <summary>Takes what a run left behind: the state, when passes began and ended, and the outputs if they came along.</summary>
    unsafe Attempt Finish(ParallelProgram program, RunOptions options, Prepared prepared, int stateWords, long words, long room, long allowed, nint answers, IReadOnlyList<int> passes)
    {
        var (schedule, recording) = (program.WebGpuSchedule, prepared.Recording);
        var bytes = (byte*)answers;
        var stateBytes = StateBytes(stateWords);
        var final = new ReadOnlySpan<uint>(bytes, stateWords);
        var times = new ReadOnlySpan<ulong>(bytes + stateBytes, passes.Count * 2);
        var outputs = bytes + stateBytes + MostPasses * 16;
        var costs = Costs(schedule, final, passes, times);
        RowsByTable = 0;
        foreach (var at in recording.ByTable) RowsByTable += final[at];

        // A run that stopped short took time too.
        var computation = times.Length > 0 && times[^1] > times[0] ? TimeSpan.FromMicroseconds((times[^1] - times[0]) / 1000.0) : default;
        if (final[GpuState.Failure] == GpuState.NoRoom)
        {
            // The next run begins with what this one lacked, and more, because it stopped before it knew everything.
            var needed = (long)final[GpuState.Detail];
            learned[program] = needed * 2.0 / Math.Max(words, 1);
            if (room < allowed) return new(null);
            return new(new(RunStatus.NeedsMoreRoom, $"The run needs at least {needed * 4} bytes, and had {room * 4}.{WhyOneWindow}", needed * 4, costs) { Computation = computation });
        }

        var most = (long)final[GpuState.Most];
        if (final[GpuState.Failure] == GpuState.Broken)
            return new(new(RunStatus.Defect, recording.Promises[(int)final[GpuState.Detail]], most * 4, costs) { Computation = computation });
        if (final[GpuState.Failure] == GpuState.NoRounds)
        {
            // Loops may take more rounds than the last time without asking the host, up to what it has allowed.
            var had = granted.GetValueOrDefault(program, firstRounds);
            if (rounds.Remove(program, out var learnedRounds) && learnedRounds.Any(r => r < had)) return new(null);
            granted[program] = had * 2;
            return new(new(RunStatus.NeedsMoreRounds, $"A repeat was not finished after {had} rounds. The next run has {had * 2}.", most * 4, costs) { Computation = computation });
        }

        learned[program] = Math.Max(learned.GetValueOrDefault(program), most * 1.25 / Math.Max(words, 1));
        var enough = new int[recording.LoopRounds.Count];
        for (var i = 0; i < enough.Length; i++) enough[i] = Math.Min(RoundsFor((int)final[recording.LoopRounds[i].Count] * recording.LoopRounds[i].Times), granted.GetValueOrDefault(program, firstRounds));
        rounds[program] = enough;
        var size = 0L;
        foreach (var output in recording.Outputs) size += (long)final[output.Rows] * output.WordsPerRow;

        // The next run has room for outputs like these to come back with it, as far as one binding shows them.
        var largest = Math.Max(FewestResults, Math.Min((ulong)allowed, Math.Min(api.MaxBinding, api.MaxBufferSize / 2) / 4));
        results[(program, options.Capture)] = (uint)Math.Clamp(BitOperations.RoundUpToPowerOf2((ulong)size), FewestResults, largest);
        var done = new DeviceResult(RunStatus.Done, null, most * 4, costs) { Computation = computation };
        return final[GpuState.Published] != 0 ? new(Given(schedule, options, done, Outputs(schedule, recording, final, (nint)outputs))) : new(done, final.ToArray());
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
                (state[place], state[place + 1], state[place + 2]) = ((uint)recording.Slot(column), (uint)next, (uint)size);
                next += size;
            }
        }

        state[GpuState.Placed] = (uint)placed;
        state[GpuState.Used] = state[GpuState.Most] = (uint)next;
    }

    static long WordsOf(Schedule schedule, InputColumns input) =>
        input.Tables.Sum(t => Enumerable.Range(0, t.Count).Sum(i => t[i] is long[] ? 2L * t.Rows : t[i] is byte[] ? (t.Rows + 3L) / 4 : t.Rows)) + (schedule.BytesWithTexts(input.Bytes?.Length ?? 0) + 3L) / 4;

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
    static unsafe T[] Copied<T>(byte* from, int length) where T : unmanaged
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
