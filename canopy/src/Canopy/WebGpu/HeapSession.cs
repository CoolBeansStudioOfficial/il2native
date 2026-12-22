using System.Numerics;
using Canopy.Parallel;

namespace Canopy.WebGpu;

/// <summary>
/// What Canopy keeps on a graphics card from one run to the next: recordings of programs, and what it learned of how much
/// memory and how many rounds they need. How kernels get onto the card is up to each back end.
/// </summary>
/// <typeparam name="K">What a back end makes of a recording.</typeparam>
abstract unsafe class HeapSession<K>(int firstRounds) where K : class
{
    /// <summary>The fewest and the most words of outputs that come back with the submission itself.</summary>
    protected const uint FewestResults = 1 << 14, MostResults = 1 << 20;

    /// <summary>What every browser provides, in bytes.</summary>
    const long UsualRoom = 128 << 20;

    /// <summary>The least room for a run, in words, and how much a new program gets for each word of its input.</summary>
    const long LeastRoom = 1 << 22, FirstGuess = 8;

    /// <summary>
    /// How many steps the kept recordings may have together. A program has a recording for inputs of about the same size and
    /// for each number of rounds, and each step of one takes some memory that nobody sees.
    /// </summary>
    const int MostSteps = 1 << 14;

    protected sealed record Prepared(GpuRecording Recording, K Kernels, uint Results)
    {
        public long LastUse { get; set; }
    }

    long uses;

    /// <summary>Takes what a run left behind: the state, when passes began and ended, and the outputs if they came along.</summary>
    protected delegate DeviceResult? Finish(ReadOnlySpan<uint> state, IReadOnlyList<int> passes, ReadOnlySpan<ulong> times, byte* outputs);

    readonly Dictionary<(ParallelProgram, bool, int, int, int, uint, int, int), Prepared> programs = [];
    readonly Dictionary<(ParallelProgram, bool), uint> results = [];
    readonly Dictionary<ParallelProgram, int> rounds = [];

    /// <summary>The most rounds that a program may have without the host being asked. Fewer are recorded once it is known how many it takes.</summary>
    readonly Dictionary<ParallelProgram, int> granted = [];

    /// <summary>How many words of memory a program took for each word of its input.</summary>
    readonly Dictionary<ParallelProgram, double> learned = [];

    public int Submissions { get; protected set; }

    /// <summary>The most words a run may have.</summary>
    protected abstract long MostWords { get; }

    /// <summary>What the start of each part of the script must be a multiple of, in words.</summary>
    protected abstract int Alignment { get; }

    /// <summary>Whether small outputs come back with the submission. Otherwise they are fetched when it is over.</summary>
    protected abstract bool HasResults { get; }

    protected IEnumerable<K> AllKernels => programs.Values.Select(p => p.Kernels);

    /// <summary>Through how many bindings kernels see a heap of so many words.</summary>
    protected virtual int WindowsOf(long room) => 1;

    protected abstract K Make(ParallelProgram program, GpuRecording recording, int windows);

    /// <summary>Gives back what a recording has for itself.</summary>
    protected abstract void Drop(K kernels);

    /// <summary>Gives back a program's kernels.</summary>
    protected abstract void Forget(ParallelProgram program);

    /// <summary>Runs everything at once, with the inputs where the state says.</summary>
    protected abstract DeviceResult? Execute(Prepared prepared, Schedule schedule, InputColumns input, uint[] state, long room, Action? afterSubmit, Finish finish);

    /// <summary>Fetches outputs that did not come with the submission.</summary>
    protected abstract Dictionary<int, Array> Fetch(Schedule schedule, GpuRecording recording, ReadOnlySpan<uint> state);

    Prepared Prepare(ParallelProgram program, bool capture, int longest, long room, int digitsFrom)
    {
        var recorded = rounds.GetValueOrDefault(program, firstRounds);

        // Runs of about the same size have the same recording.
        var doublings = BitOperations.Log2((uint)longest) + 1;
        var windows = WindowsOf(room);
        room = (long)BitOperations.RoundUpToPowerOf2((ulong)room);
        var given = HasResults ? results.GetValueOrDefault((program, capture), FewestResults) : 0;
        var key = (program, capture, recorded, doublings, BitOperations.Log2((ulong)room), given, digitsFrom, windows);
        uses++;
        if (programs.TryGetValue(key, out var known))
        {
            known.LastUse = uses;
            return known;
        }

        var recording = new GpuRecording(program.WebGpuSchedule, capture, Alignment, room, given, recorded, doublings, digitsFrom);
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

        return programs[key] = new(recording, Make(program, recording, windows), given) { LastUse = uses };
    }

    public DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options, int digitsFrom, Action? afterSubmit)
    {
        Submissions = 0;
        var schedule = program.WebGpuSchedule;
        var longest = input.Tables.Select(t => t.Rows).Append(input.Bytes?.Length ?? 0).Max();
        var words = WordsOf(schedule, input);
        var allowed = Math.Min((options.Memory ?? UsualRoom) / 4, MostWords);
        var room = Math.Min(
            allowed,
            Math.Max(LeastRoom, (long)(Math.Max(words, 1) * learned.GetValueOrDefault(program, FirstGuess))));
        if (words > room) return new(RunStatus.NeedsMoreRoom, $"The input alone needs {words * 4} bytes.", words * 4, []);
        var prepared = Prepare(program, options.Capture, longest, room, digitsFrom);
        var recording = prepared.Recording;

        var initial = new uint[recording.StateSize];
        PlaceInputs(schedule, recording, input, initial);
        initial[GpuState.Room] = (uint)room;

        var finished = Execute(prepared, schedule, input, initial, room, afterSubmit, (final, passes, times, outputs) =>
        {
            var costs = Costs(schedule, final, passes, times);
            if (final[GpuState.Failure] == GpuState.NoRoom)
            {
                // The next run begins with what this one lacked, and more, because it stopped before it knew everything.
                var needed = (long)final[GpuState.Detail];
                learned[program] = needed * 2.0 / Math.Max(words, 1);
                if (room < allowed) return null;
                return new(RunStatus.NeedsMoreRoom, $"The run needs at least {needed * 4} bytes, and had {room * 4}.", needed * 4, costs);
            }

            var most = (long)final[GpuState.Most];
            if (final[GpuState.Failure] == GpuState.Broken)
                return new(RunStatus.Defect, recording.Promises[(int)final[GpuState.Detail]], most * 4, costs);
            if (final[GpuState.Failure] == GpuState.NoRounds)
            {
                var had = rounds.GetValueOrDefault(program, firstRounds);
                var allowedRounds = granted.GetValueOrDefault(program, firstRounds);
                if (had < allowedRounds)
                {
                    rounds[program] = allowedRounds;
                    return null;
                }

                rounds[program] = granted[program] = had * 2;
                return new(RunStatus.NeedsMoreRounds, $"A repeat was not finished after {had} rounds. The next run has {had * 2}.", most * 4, costs);
            }

            learned[program] = Math.Max(learned.GetValueOrDefault(program), most * 1.25 / Math.Max(words, 1));
            var taken = 0;
            foreach (var (count, stands) in recording.LoopRounds) taken = Math.Max(taken, (int)final[count] * stands);
            rounds[program] = Math.Min(RoundsFor(taken), granted.GetValueOrDefault(program, firstRounds));
            var size = 0L;
            foreach (var output in recording.Outputs) size += (long)final[output.Rows] * output.WordsPerRow;
            results[(program, options.Capture)] = (uint)Math.Clamp(BitOperations.RoundUpToPowerOf2((ulong)size), FewestResults, MostResults);
            var columns = outputs != null && final[GpuState.Published] != 0
                ? Outputs(schedule, recording, final, outputs)
                : Fetch(schedule, recording, final);
            return new(RunStatus.Done, null, most * 4, costs)
            {
                Computation = times.Length > 0 && times[^1] > times[0] ? TimeSpan.FromMicroseconds((times[^1] - times[0]) / 1000.0) : default,
                Facts = [.. schedule.Facts.Select(f => f.IsOutput || options.Capture ? f.Columns.Select(c => columns[c]).ToArray() : null)],
                Unknown = [.. schedule.Facts.Select(f => f.UnknownRows != 0 && (f.IsOutput || options.Capture) ? f.Unknown.Select(c => columns[c]).ToArray() : null)],
                Written = schedule.Rules.Where(r => r.Bytes >= 0).ToDictionary(r => r.Name, r => (byte[])columns[r.Bytes]),
            };
        });

        // Only a guess of the memory or the rounds was too small, and not what the host allows. The attempt left nothing behind.
        return finished ?? Run(program, input, options, digitsFrom, afterSubmit);
    }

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
            var rows = isBytes ? input.Bytes!.Length : input.Tables[position++].Rows;
            state[GpuRecording.Rows(table.Rows)] = (uint)rows;
            foreach (var column in table.Columns)
            {
                var size = isBytes || schedule.Columns[column] == 's' ? (rows + 3L) / 4 : schedule.Columns[column] == 'w' ? 2L * rows : rows;
                if (size == 0) continue;
                state[recording.Slot(column)] = (uint)next;
                state[recording.Slot(column) + 1] = (uint)size;
                state[recording.PlacesStart + placed++] = (uint)recording.Slot(column);
                next += size;
            }
        }

        state[GpuState.Placed] = (uint)placed;
        state[GpuState.Used] = state[GpuState.Most] = (uint)next;
    }

    static long WordsOf(Schedule schedule, InputColumns input) =>
        input.Tables.Sum(t => Enumerable.Range(0, t.Count).Sum(i => t[i] is long[] ? 2L * t.Rows : t[i] is byte[] ? (t.Rows + 3L) / 4 : t.Rows)) + ((input.Bytes?.Length ?? 0) + 3L) / 4;

    /// <summary>The columns of the outputs, which follow one another.</summary>
    protected static Dictionary<int, Array> Outputs(Schedule schedule, GpuRecording recording, ReadOnlySpan<uint> state, byte* bytes)
    {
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
    static T[] Copied<T>(byte* from, int length) where T : unmanaged
    {
        const int Part = 1 << 20;
        var array = GC.AllocateUninitializedArray<T>(length);
        var parts = (int)(((long)length * sizeof(T) + Part - 1) / Part);
        if (parts <= 2)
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
