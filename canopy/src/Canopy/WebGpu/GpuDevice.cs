using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Canopy.Parallel;

namespace Canopy.WebGpu;

/// <summary>One graphics card. Runs on it take turns.</summary>
/// <param name="open">Opens it, again after it was lost.</param>
/// <param name="blocks">Whether a run can be waited for, which a browser cannot.</param>
sealed class GpuDevice(string name, bool isDedicated, Func<ValueTask<GpuApi>> open, bool blocks) : Device, IDisposable
{
    readonly SemaphoreSlim turn = new(1);
    GpuSession? session;


    /// <summary>The width of the windows that the session was opened with.</summary>
    int opened;
    public override string Name => name;

    /// <summary>The PCI number of who made the card.</summary>
    internal bool IsDedicated => isDedicated;


    /// <summary>From how many rows on it goes which way. Set them before the first run.</summary>
    internal GpuBounds Bounds { get; set; } = GpuBounds.Usual(isDedicated);

    /// <summary>For tests: how many rows the last run grouped by a table.</summary>
    internal long RowsByTable => session?.RowsByTable ?? 0;

    internal int FirstRounds
    {
        get => Bounds.FirstRounds;
        set => Bounds = Bounds with { FirstRounds = value };
    }

    internal int Parts
    {
        get => Bounds.Parts;
        set => Bounds = Bounds with { Parts = value };
    }

    internal int DigitsFrom
    {
        get => Bounds.DigitsFrom;
        set => Bounds = Bounds with { DigitsFrom = value };
    }

    internal int AtOnceFrom
    {
        get => Bounds.AtOnceFrom;
        set => Bounds = Bounds with { AtOnceFrom = value };
    }

    internal int WindowBits
    {
        get => Bounds.WindowBits;
        set => Bounds = Bounds with { WindowBits = value };
    }

    /// <summary>For tests: the most dispatches that a submission of the last run had.</summary>
    internal int MostDispatches => session!.MostDispatches;

    /// <summary>For tests: is told how long each submission took, with the card's name.</summary>
    internal Action<string, double>? SubmissionEnded { get; set; }

    /// <summary>For tests: what the heap holds when a run begins.</summary>
    internal HeapLeft Left { get; set; }

    /// <summary>For tests: the card is as one that computes wrong what it sees through many bindings.</summary>
    internal bool FailsProbe { get; set; }

    /// <summary>For tests: whether the card computes that right, if it was asked.</summary>
    internal bool? SeesWindows => session?.Probed;

    /// <summary>For tests: how many kernels were translated at the same time, at the most.</summary>
    internal int MostTranslatedAtOnce => session?.MostTranslatedAtOnce ?? 0;

    /// <summary>What the last run gave to the queue, for tests.</summary>
    internal int Submissions { get; private set; }

    /// <summary>For tests: how long each column of the last run's outputs says it is, in words.</summary>
    internal IReadOnlyDictionary<int, long> OutputSizes => session!.OutputSizes;

    internal int Waits { get; private set; }

    /// <summary>For tests: called after a run is submitted, while the device works.</summary>
    internal Action? AfterSubmit { get; set; }

    /// <summary>For tests: takes the device away.</summary>
    internal void Lose() => session!.Destroy();

    /// <summary>For tests: what the card has, as if it had no more.</summary>
    internal ulong MostBytes { get; set; } = ulong.MaxValue;

    /// <summary>For tests: what a submission of a run is meant to take.</summary>
    internal double SecondsPerSubmission { get; set; } = GpuSession.UsualSecondsPerSubmission;

    /// <summary>For tests: called while the card's kernels are being prepared.</summary>
    internal Action? WhilePreparing { get; set; }

    /// <summary>What the card's own kernels take to prepare, and what each character of a program's takes, as measured on one computer.</summary>
    const double SecondsToOpen = 1.5, SecondsPerCharacter = 4e-6;

    /// <summary>Which programs are prepared. Read without waiting for a turn.</summary>
    readonly ConcurrentDictionary<ParallelProgram, bool> ready = new();

    internal override TimeSpan ExpectedPreparation(ParallelProgram program) =>
        ready.ContainsKey(program) ? default : TimeSpan.FromSeconds((ready.IsEmpty ? SecondsToOpen : 0) + program.WebGpu.Sum(k => (long)k.Length) * SecondsPerCharacter);

    internal override TimeSpan Prepare(ParallelProgram program)
    {
        if (!blocks) throw new InvalidOperationException("A browser cannot wait for its graphics card. Call PrepareAsync.");
        turn.Wait();
        try
        {
            WhilePreparing?.Invoke();

            // A native library has finished what it is asked for when it returns.
            return Preparing(program).GetAwaiter().GetResult();
        }
        finally
        {
            turn.Release();
        }
    }

    internal override async ValueTask<TimeSpan> PrepareAsync(ParallelProgram program)
    {
        await turn.WaitAsync();
        try
        {
            WhilePreparing?.Invoke();
            return await Preparing(program);
        }
        finally
        {
            turn.Release();
        }
    }

    async ValueTask<TimeSpan> Preparing(ParallelProgram program)
    {
        var start = Stopwatch.GetTimestamp();
        Renew();
        if (session is null) (session, opened) = (await GpuSession.OpenAsync(await open(), WindowBits), WindowBits);
        await session.Translated(program);
        ready[program] = true;
        return Stopwatch.GetElapsedTime(start);
    }

    /// <summary>
    /// A device that was lost is given up, with what was prepared on it. So is one that was opened to see the heap through other windows, as
    /// its kernels were translated for those.
    /// </summary>
    void Renew()
    {
        if (session is null || (!session.IsLost && opened == WindowBits)) return;
        session.Dispose();
        session = null;
        ready.Clear();
    }

    internal override Backend Backend => Backend.WebGpu;

    internal override bool RunsSolutions => true;

    internal override bool Has(ParallelProgram program) => program.WebGpuSchedule.Commands is not [Unsupported];

    internal override DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options)
    {
        if (!blocks) throw new InvalidOperationException("A browser cannot wait for its graphics card. Call RunAsync.");
        turn.Wait();
        try
        {
            // A native library has finished what it is asked for when it returns, so nothing is left to wait for.
            return Running(program, input, options).GetAwaiter().GetResult();
        }
        finally
        {
            turn.Release();
        }
    }

    internal override async ValueTask<DeviceResult> RunAsync(ParallelProgram program, InputColumns input, RunOptions options)
    {
        await turn.WaitAsync();
        try
        {
            return await Running(program, input, options);
        }
        finally
        {
            turn.Release();
        }
    }

    async ValueTask<DeviceResult> Running(ParallelProgram program, InputColumns input, RunOptions options)
    {
        Renew();

        try
        {
            var opening = TimeSpan.Zero;
            if (session is null)
            {
                var start = Stopwatch.GetTimestamp();
                session = await GpuSession.OpenAsync(await open(), WindowBits);
                (opening, opened) = (Stopwatch.GetElapsedTime(start), WindowBits);
            }

            (session.Preparing, session.MostBytes, session.FailsProbe, session.SecondsPerSubmission) = (default, MostBytes, FailsProbe, SecondsPerSubmission);
            session.Left = Left;
            session.SubmissionEnded = SubmissionEnded is { } told ? seconds => told(Name, seconds) : null;
            var result = await session.RunAsync(program, input, options, Bounds, AfterSubmit);
            (Submissions, Waits) = (session.Submissions, session.Waits);
            ready[program] = true;
            return result with { Preparation = opening + session.Preparing };
        }
        catch (DeviceLostException failure)
        {
            // Section 4.1 of CANOPY.md: memory that ran out is a run that needs more room, whoever has the rest.
            var asked = (long)(session?.Asked ?? 0);

            // The card may not know itself that it was reset, so the next run does not ask it.
            if (session is not null && !failure.IsOutOfMemory) session.IsLost = true;
            return failure.IsOutOfMemory
                ? new(RunStatus.NeedsMoreRoom, $"The card had no memory left for the {asked} bytes asked for.", asked, []) { Next = asked > 0 ? options with { Tried = options.Tried.Refusing(asked) } : null }
                : new(RunStatus.DeviceLost, failure.Message, 0, []);
        }
    }

    public void Dispose()
    {
        turn.Wait();
        try
        {
            session?.Dispose();
            session = null;
        }
        finally
        {
            turn.Release();
        }
    }
}

/// <summary>What Canopy keeps on a device from one run to the next. After the device is lost, a new one is needed.</summary>
sealed partial class GpuSession : IDisposable
{
    const ulong MapRead = 1, CopySource = 4, CopyTarget = 8, Storage = 0x80, Indirect = 0x100, QueryResolve = 0x200;

    const uint MostPasses = 2048;

    /// <summary>A buffer of so many bytes is kept even if a run needs far less.</summary>
    const ulong LittleRoom = 1 << 24;

    public sealed class Buffer
    {
        public nint Handle;
        public ulong Size;
    }

    /// <summary>What a heap in some number of windows needs.</summary>
    public sealed record Views(nint Layout, nint PipelineLayout, Dictionary<string, nint> Commands);

    public sealed record Loaded(Buffer Script, Views Views, int Windows, IReadOnlyList<nint> Pipelines);

    readonly GpuApi api;

    public int MostTranslatedAtOnce => api.MostTranslatedAtOnce;

    readonly nint secondLayout;
    readonly nint times;
    readonly long mostWords;
    readonly uint alignment;
    readonly bool hasSubgroups;
    readonly int windowBits;
    readonly Dictionary<int, Views> views = [];

    /// <summary>What is recorded for the next submission.</summary>
    readonly List<nint> recorded = [];

    readonly Dictionary<(ParallelProgram, int), IReadOnlyList<nint>> kernels = [];
    readonly Buffer state = new(), arguments = new(), result = new(), answer = new(), resolved = new(), said = new();

    /// <summary>
    /// The heap: a buffer for each window. All but the last that a run uses are as long as a window. So a run may have more memory than one
    /// buffer can: a browser need not allow a buffer of more than 256 MiB, and five windows of 128 are 640.
    /// </summary>
    readonly Buffer[] heap = [.. Enumerable.Range(0, Windows.Most).Select(_ => new Buffer())];

    GpuSession(GpuApi api, int mostBits)
    {
        this.api = api;
        hasSubgroups = api.HasSubgroups;
        windowBits = Math.Min(BitOperations.Log2(Math.Min(api.MaxBinding, api.MaxBufferSize) / 4), mostBits);
        var windows = Math.Min(Windows.Most, api.MaxStorageBuffers - Windows.FirstBinding);
        mostWords = Math.Min((long)Math.Max(1, windows) << windowBits, 1L << 31);
        alignment = api.Alignment / 4;
        secondLayout = api.Layout([(GpuBinding.Storage, false)]);
        if (api.HasTimestamps) times = api.Timestamps(2 * MostPasses);
    }

    public static async ValueTask<GpuSession> OpenAsync(GpuApi api, int mostBits)
    {
        var session = new GpuSession(api, mostBits);
        await session.ViewsOf(1);
        return session;
    }

    /// <summary>The commands and the layouts for a heap in so many windows.</summary>
    async ValueTask<Views> ViewsOf(int windows)
    {
        if (views.TryGetValue(windows, out var known)) return known;
        var first = api.Layout([(GpuBinding.Storage, false), (GpuBinding.Storage, false), (GpuBinding.ReadOnlyStorage, true), .. Enumerable.Repeat((GpuBinding.Storage, false), windows - 1)]);
        var result = new Views(first, api.PipelineLayout(first, secondLayout), []);
        IReadOnlyList<string> commands = hasSubgroups ? [.. GpuCommands.All, .. GpuCommands.WithSubgroups.Where(c => c == GpuCommands.SweepScatter ? api.SweepsDigits && !api.HasWideSubgroups : (c != GpuCommands.SweepScatterWide && c != GpuCommands.SweepCountWide) || (api.SweepsDigits && api.HasWideSubgroups))] : GpuCommands.All;
        var made = await Pipelines(commands, windows, result.PipelineLayout);
        for (var i = 0; i < made.Count; i++) result.Commands.Add(commands[i], made[i]);
        return views[windows] = result;
    }

    /// <summary>Whether the device is gone, as it says itself or as a run has found.</summary>
    public bool IsLost { get => field || api.Lost is not null; set; }

    /// <summary>Through how many bindings kernels see a heap of so many words.</summary>
    int WindowsOf(long room) => (int)((room + (1L << windowBits) - 1) >> windowBits);

    /// <summary>What the heap is filled with before a run.</summary>
    public HeapLeft Left { get; set; }

    /// <summary>How long the last run had kernels translated and recordings made.</summary>
    public TimeSpan Preparing { get; set; }

    /// <summary>Has a program's kernels translated for a heap that one window covers, if they are not.</summary>
    public async ValueTask Translated(ParallelProgram program)
    {
        var view = await ViewsOf(1);
        if (!kernels.ContainsKey((program, 1))) kernels[(program, 1)] = await Pipelines([.. program.WebGpu], 1, view.PipelineLayout);
    }

    async ValueTask<Loaded> Make(ParallelProgram program, GpuRecording recording, int windows)
    {
        var view = await ViewsOf(windows);
        if (!kernels.TryGetValue((program, windows), out var made)) kernels[(program, windows)] = made = await Pipelines(
            [.. program.WebGpu.Select(t => hasSubgroups || !GpuCommands.NeedsSubgroups(t) ? t : GpuCommands.Unused)], windows, view.PipelineLayout);
        var script = new Buffer();
        Reserve(script, (ulong)recording.Script.Length * 4, Storage | CopyTarget);
        Write<uint>(script.Handle, 0, recording.Script);
        return new(script, view, windows, made);
    }

    /// <summary>Gives back what a recording has for itself.</summary>
    void Drop(Loaded kernels) => Free(kernels.Script);

    /// <summary>Gives back a program's kernels.</summary>
    void Forget(ParallelProgram program)
    {
        foreach (var key in kernels.Keys.Where(k => ReferenceEquals(k.Item1, program)).ToList())
        {
            foreach (var pipeline in kernels[key]) api.ReleasePipeline(pipeline);
            kernels.Remove(key);
        }
    }

    /// <summary>Runs everything at once, with the inputs where the state says.</summary>
    async ValueTask<T> Execute<T>(Prepared prepared, Schedule schedule, InputColumns input, uint[] initial, long room, long results, Action? afterSubmit, Func<nint, IReadOnlyList<int>, T> finish)
    {
        api.ClearError();
        var recording = prepared.Recording;
        Asked = (ulong)room * 4;
        if (Asked > MostBytes) throw new DeviceLostException(DeviceLostException.NoMemory);
        // A kernel may see the heap as entries of four words.
        var size = (ulong)(room + 3 & ~3L) * 4;
        var windows = prepared.Kernels.Windows;
        for (var i = 0; i < heap.Length; i++)
        {
            if (i < windows) Reserve(heap[i], Math.Min(size - (ulong)i * WindowSize, WindowSize), Storage | CopySource | CopyTarget);
            else Free(heap[i]);
        }

        // Two or four words for each workgroup of a kernel that finds totals in one pass, and as many before them.
        // For the sort in one sweep a word for each of 256 digits of each tile of 4,096 rows, twice, since each pass clears it for the next. A row
        // that is sorted takes four words of the heap at least. Pairs of a join take none, so where there are such there is room for as many as have numbers, which is 4 MB.
        var ofPairs = recording.HasPairs ? ((1UL << 31) / GpuCommands.RowsAtOnce + 2) * 8 : 0;
        Reserve(said, Math.Max(ofPairs, Math.Max(((size / 4 / GpuCommands.RowsAtOnce) + 2) * 16, (size / 128 + 1024) * 4)), Storage);
        Reserve(state, (ulong)(initial.Length + 1) * 4, Storage | CopySource | CopyTarget);
        Reserve(arguments, (ulong)recording.Works * 12, Storage | Indirect | CopySource);
        Reserve(result, (ulong)results * 4, Storage | CopySource);
        Reserve(resolved, MostPasses * 16, QueryResolve | CopySource);
        var stateBytes = StateBytes(initial.Length);
        var answerSize = stateBytes + MostPasses * 16 + (ulong)results * 4 + (learnsIdle ? (ulong)recording.Works * 12 : 0);
        Reserve(answer, answerSize + 4, MapRead | CopyTarget);

        if (Left != HeapLeft.AsItIs)
        {
            var words = HeapFill.Of(Left);
            for (var at = 0L; at < (long)size / 4; at += HeapFill.Words)
                WriteHeap<uint>(at, words.AsSpan(0, (int)Math.Min(HeapFill.Words, (long)size / 4 - at)));
        }

        WriteInputs(schedule, recording, input, initial);
        var mine = unchecked(++turn);
        Write<uint>(state.Handle, 0, [.. initial, mine]);
        unended.Clear();
        try
        {
            var passes = await Submit(prepared, initial.Length, stateBytes, results, answerSize, isTimedByRule);
            afterSubmit?.Invoke();
            Waits++;
            return await api.Read(answer.Handle, answerSize + 4, answers =>
            {
                if (Marshal.ReadInt32(answers + (nint)answerSize) != unchecked((int)mine)) throw new DeviceLostException("The card was reset before the run was done.");

                // Reading waits for all that was given to the queue. What was still out ended no later than now.
                if (unended.Count > 0) Ended(unended.Peek().Since);
                unended.Clear();
                return finish(answers, passes);
            });
        }
        catch (DeviceLostException lost)
        {
            throw new DeviceLostException($"{lost.Message} {Witness()}");
        }
    }

    /// <summary>
    /// The number of the last run. A driver that resets a card because of what another program did ends what is waited for as if all of it had been done, and only the next thing that it is given
    /// is refused. So each run brings a number after its state, and the last command of all copies it to the end of the answer. Where that has another one, the card did not come so far.
    /// </summary>
    uint turn;

    /// <summary>The bytes that the state takes at the start of the answer.</summary>
    static ulong StateBytes(int words) => ((ulong)words * 4 + 7) / 8 * 8;

    public void Destroy() => api.Destroy();

    /// <summary>Has the driver translate kernels for a heap in so many windows.</summary>
    async ValueTask<IReadOnlyList<nint>> Pipelines(IReadOnlyList<string> written, int windows, nint layout) =>
        await api.Pipelines([.. written.Select(t => Windows.In(t, windows, windowBits))], layout);

    /// <summary>
    /// Makes a buffer at least so large, unless it already is. One that is far too large is replaced, so that a large
    /// run does not keep the card's memory from everyone else for as long as the device is open.
    /// </summary>
    void Reserve(Buffer buffer, ulong size, ulong usage)
    {
        if (buffer.Size >= size && (buffer.Size / 4 <= size || buffer.Size <= LittleRoom)) return;
        Free(buffer);
        buffer.Handle = api.NewBuffer(size, usage);
        buffer.Size = size;
    }

    void Free(Buffer buffer)
    {
        if (buffer.Handle == 0) return;
        api.DestroyBuffer(buffer.Handle);
        (buffer.Handle, buffer.Size) = (0, 0);
    }

    void Write<T>(nint buffer, long word, ReadOnlySpan<T> values) where T : unmanaged =>
        api.Write(buffer, (ulong)word * 4, MemoryMarshal.AsBytes(values));

    /// <summary>Writes to the heap, whose windows a column may cross.</summary>
    void WriteHeap<T>(long word, ReadOnlySpan<T> values) where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(values);
        while (bytes.Length > 0)
        {
            var inside = word & ((1L << windowBits) - 1);
            var here = (int)Math.Min(bytes.Length, (long)WindowSize - inside * 4);
            Write(heap[word >> windowBits].Handle, inside, bytes[..here]);
            word += here / 4;
            bytes = bytes[here..];
        }
    }

    /// <summary>How many bytes a window has.</summary>
    ulong WindowSize => 4UL << windowBits;


    void WriteInputs(Schedule schedule, GpuRecording recording, InputColumns input, uint[] state)
    {
        var position = 0;
        foreach (var table in schedule.Inputs)
        {
            if (schedule.Columns[table.Columns[0]] == 'b')
            {
                var (start, bytes) = ((long)state[recording.Slot(table.Columns[0])], input.Bytes ?? []);
                WriteBytes(start, bytes);
                WriteBytes(start + Schedule.TextsAfter(bytes.Length) / 4, schedule.Texts);
                continue;
            }

            var rows = input.Tables[position++];
            if (rows.Rows == 0) continue;
            for (var i = 0; i < table.Columns.Length; i++)
            {
                var place = (long)state[recording.Slot(table.Columns[i])];
                if (rows[i] is byte[] small) WriteBytes(place, small.AsSpan(0, rows.Rows));
                else if (rows[i] is long[] wide) WriteHeap<long>(place, wide.AsSpan(0, rows.Rows));
                else WriteHeap<int>(place, ((int[])rows[i]).AsSpan(0, rows.Rows));
            }
        }
    }

    /// <summary>Writes bytes to whole words of the heap.</summary>
    void WriteBytes(long place, ReadOnlySpan<byte> bytes)
    {
        var whole = bytes.Length / 4 * 4;
        if (whole > 0) WriteHeap(place, bytes[..whole]);
        if (whole == bytes.Length) return;
        Span<byte> rest = stackalloc byte[4];
        rest.Clear();
        bytes[whole..].CopyTo(rest);
        WriteHeap<byte>(place + whole / 4, rest);
    }

    /// <summary>Records an operation.</summary>
    void Record(GpuOp op, params ReadOnlySpan<nint> needs)
    {
        recorded.Add((nint)op);
        foreach (var value in needs) recorded.Add(value);
    }

    /// <summary>The submissions that nothing has said have ended, oldest first: how many dispatches each has, where it begins and when it was given.</summary>
    readonly Queue<(int Dispatches, GpuStep? Begins, long Since)> unended = [];

    /// <summary>When a submission of the run that is going on was last seen to have ended, and the longest that one of them took.</summary>
    long lastEnded;
    double longestSeconds;

    /// <summary>For tests: the most dispatches that a submission of the last run had.</summary>
    public int MostDispatches { get; private set; }

    /// <summary>For tests: is told how long each submission took.</summary>
    public Action<double>? SubmissionEnded { get; set; }

    /// <summary>Submits everything at once, and returns which rule each timed pass belongs to.</summary>
    async ValueTask<List<int>> Submit(Prepared prepared, int stateWords, ulong stateBytes, long results, ulong answerSize, bool isWanted)
    {
        var recording = prepared.Recording;
        (nint, ulong, ulong) WindowAt(int i) => (heap[i].Handle, 0, Math.Min(heap[i].Size, WindowSize));
        var first = api.Group(prepared.Kernels.Views.Layout,
        [
            WindowAt(0), (state.Handle, 0, state.Size), (prepared.Kernels.Script.Handle, 0, (ulong)recording.PartSize * 4),
            .. Enumerable.Range(1, prepared.Kernels.Windows - 1).Select(WindowAt),
        ]);
        var toArguments = api.Group(secondLayout, [(arguments.Handle, 0, arguments.Size)]);
        var toResult = api.Group(secondLayout, [(result.Handle, 0, result.Size)]);
        var toSaid = api.Group(secondLayout, [(said.Handle, 0, said.Size)]);
        recorded.Clear();
        var passes = new List<int>();
        var isOpen = false;
        nint second = 0, pipeline = 0;

        // With too many passes to time each, only the whole is timed. Passes beyond those that can be timed are part of the last one.
        var isTimed = isWanted && times != 0;
        var isDivided = isTimed && Passes(recording.Steps) + (uint)(recording.Steps.Count / dispatchesEach) <= MostPasses;
        var (size, dispatched) = (dispatchesEach, 0);
        var ahead = new Queue<Func<ValueTask>>();
        GpuStep? begins = null;
        lastEnded = 0;
        foreach (var step in recording.Steps)
        {
            // What has been recorded goes to the card before it takes longer than the driver allows. The next pass goes on from
            // there, and only the last submission is waited for.
            if (dispatched == size)
            {
                Record(GpuOp.EndPass);
                SubmitRecorded(dispatched, begins);
                recorded.Clear();
                (isOpen, dispatched) = (false, 0);

                // One piece stays ahead on the card. What the one before it took says whether the next is shorter than it may be.
                ahead.Enqueue(api.Mark());
                if (ahead.Count > 1)
                {
                    await ahead.Dequeue()();
                    var ended = unended.Dequeue();
                    var took = Ended(ended.Since);
                    if (took < allowed / 4) size = (int)Math.Min((long)size * 2, dispatchesEach);
                    else if (took > allowed / 2) size = Math.Max(size / 2, 1);
                }
            }

            if (dispatched++ == 0) begins = step;
            if (!isOpen || (isDivided && passes[^1] != step.Rule && passes.Count < MostPasses))
            {
                if (isOpen) Record(GpuOp.EndPass);
                var isCounted = isTimed && passes.Count < MostPasses;
                Record(GpuOp.BeginPass, isCounted ? passes.Count * 2 : -1, times);
                isOpen = true;
                if (passes.Count < MostPasses) passes.Add(isDivided ? step.Rule : -1);
                (second, pipeline) = (0, 0);
            }

            var wanted = step.Command is { } command ? prepared.Kernels.Views.Commands[command] : prepared.Kernels.Pipelines[step.Kernel];
            if (wanted != pipeline) Record(GpuOp.Pipeline, pipeline = wanted);
            Record(GpuOp.First, first, (nint)((uint)step.Script * 4));

            // A kernel may not be able to write the arguments that say how much it does.
            var other = step.Work < 0 ? toArguments : step.IsSaying || GpuCommands.IsSaying(step.Command) ? toSaid : toResult;
            if (other != second) Record(GpuOp.Second, second = other);
            if (step.Work < 0) Record(GpuOp.Dispatch);
            else Record(GpuOp.Indirect, arguments.Handle, step.Work * 12);
            if (step.IsPart) dispatched = size;
        }

        if (isOpen) Record(GpuOp.EndPass);
        Record(GpuOp.Copy, state.Handle, 0, answer.Handle, 0, stateWords);
        if (isTimed)
        {
            Record(GpuOp.Resolve, times, passes.Count * 2, resolved.Handle);
            Record(GpuOp.Copy, resolved.Handle, 0, answer.Handle, (nint)(stateBytes / 4), passes.Count * 4);
        }

        Record(GpuOp.Copy, result.Handle, 0, answer.Handle, (nint)((stateBytes + MostPasses * 16) / 4), (nint)results);
        if (learnsIdle) Record(GpuOp.Copy, arguments.Handle, 0, answer.Handle, (nint)((stateBytes + MostPasses * 16) / 4 + (ulong)results), recording.Works * 3);
        Record(GpuOp.Copy, state.Handle, stateWords, answer.Handle, (nint)(answerSize / 4), 1);
        SubmitRecorded(dispatched, begins);
        api.ReleaseGroup(first);
        api.ReleaseGroup(toArguments);
        api.ReleaseGroup(toResult);
        api.ReleaseGroup(toSaid);
        return isTimed ? passes : [];
    }

    static uint Passes(IReadOnlyList<GpuStep> steps)
    {
        var passes = 1u;
        for (var i = 1; i < steps.Count; i++)
            if (steps[i].Rule != steps[i - 1].Rule)
                passes++;
        return passes;
    }

    void SubmitRecorded(int dispatches, GpuStep? begins)
    {
        api.Submit(CollectionsMarshal.AsSpan(recorded));
        unended.Enqueue((dispatches, begins, System.Diagnostics.Stopwatch.GetTimestamp()));
        MostDispatches = Math.Max(MostDispatches, dispatches);
        Submissions++;
    }

    /// <summary>
    /// Notes that the oldest submission still out has ended, and gives the time it took: since it was submitted, or since the one
    /// before it was seen to have ended, if that was later.
    /// </summary>
    double Ended(long since)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var seconds = System.Diagnostics.Stopwatch.GetElapsedTime(Math.Max(since, lastEnded), now).TotalSeconds;
        lastEnded = now;
        longestSeconds = Math.Max(longestSeconds, seconds);
        SubmissionEnded?.Invoke(seconds);
        return seconds;
    }

    /// <summary>What is known of the submissions of a run whose device is lost.</summary>
    string Witness()
    {
        if (unended.Count == 0) return "No submission of the run was out.";
        var (_, begins, _) = unended.Peek();
        var name = begins is not { } step ? "nothing"
            : step.Command is not { } text ? $"kernel {step.Kernel} of rule {step.Rule}"
            : GpuCommands.All.ToList().IndexOf(text) is >= 0 and var at ? $"command kernel {at} of GpuCommands.All"
            : $"command kernel {GpuCommands.WithSubgroups.ToList().IndexOf(text)} of GpuCommands.WithSubgroups";
        return $"{unended.Count} submissions were out, of {string.Join(" and ", unended.Select(s => s.Dispatches))} dispatches. The longest of this run that ended took {longestSeconds:F2} s. The first that did not end begins with {name}.";
    }

    public void Dispose()
    {
        foreach (var buffer in (Buffer[])[.. heap, state, arguments, result, answer, resolved, said, .. programs.Values.Select(p => p.Kernels).Select(k => k.Script)]) Free(buffer);
        foreach (var pipeline in views.Values.SelectMany(v => v.Commands.Values).Concat(kernels.Values.SelectMany(k => k))) api.ReleasePipeline(pipeline);
        if (times != 0) api.ReleaseTimestamps(times);
        foreach (var view in views.Values)
        {
            api.ReleasePipelineLayout(view.PipelineLayout);
            api.ReleaseLayout(view.Layout);
        }

        api.ReleaseLayout(secondLayout);
        api.Dispose();
    }
}
