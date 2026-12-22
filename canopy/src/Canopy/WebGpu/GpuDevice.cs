using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Canopy.Parallel;

namespace Canopy.WebGpu;

/// <summary>One graphics card. Runs on it take turns.</summary>
sealed unsafe class GpuDevice(WebGpuLibrary library, Native native, WebGpuLibrary.AdapterChoice choice, string name, uint vendor) : Device, IDisposable
{
    readonly Lock turn = new();
    GpuSession? session;

    public override string Name => name;

    /// <summary>The PCI number of who made the card.</summary>
    internal uint Vendor => vendor;

    /// <summary>How many rounds of a repeat are recorded until a run needed more. Set it before the first run.</summary>
    internal int FirstRounds { get; set; } = 64;

    /// <summary>From how many rows on, as a power of two, sorting goes by digits and not by merging.</summary>
    internal int DigitsFrom { get; set; } = GpuRecording.UsualDigitsFrom;

    /// <summary>For tests: the most words of the heap that a kernel may see through one binding, as a power of two. Set it before the first run.</summary>
    internal int WindowBits { get; set; } = 30;

    /// <summary>What the last run gave to the queue, for tests.</summary>
    internal int Submissions { get; private set; }

    /// <summary>For tests: called after a run is submitted, while the device works.</summary>
    internal Action? AfterSubmit { get; set; }

    /// <summary>For tests: takes the device away.</summary>
    internal void Lose() => session!.Destroy();

    internal override bool IsGpu => true;

    internal override bool RunsSolutions => true;

    internal override bool Has(ParallelProgram program) => program.WebGpuSchedule.Commands is not [Unsupported];

    internal override DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options)
    {
        lock (turn)
        {
            if (session is { IsLost: true })
            {
                session.Dispose();
                session = null;
            }

            try
            {
                session ??= new(library, native, choice, FirstRounds, WindowBits);
                var result = session.Run(program, input, options, DigitsFrom, AfterSubmit);
                Submissions = session.Submissions;
                return result;
            }
            catch (DeviceLostException lost)
            {
                return new(RunStatus.DeviceLost, lost.Message, 0, []);
            }
        }
    }

    public void Dispose()
    {
        lock (turn) session?.Dispose();
    }
}

sealed class DeviceLostException(string message) : Exception(message);

/// <summary>What Canopy keeps on a device from one run to the next. After the device is lost, a new one is needed.</summary>
sealed unsafe class GpuSession : IDisposable
{
    const ulong MapRead = 1, CopySource = 4, CopyTarget = 8, Storage = 0x80, Indirect = 0x100, QueryResolve = 0x200;

    /// <summary>The fewest and the most words of outputs that come back with the submission itself.</summary>
    const uint FewestResults = 1 << 14, MostResults = 1 << 20;

    const uint MostPasses = 2048;

    /// <summary>A buffer of so many bytes is kept even if a run needs far less.</summary>
    const ulong LittleRoom = 1 << 24;

    /// <summary>What a storage buffer can have on every device that supports WebGPU, in bytes.</summary>
    const long UsualRoom = 128 << 20;

    /// <summary>The least room for a run, in words, and how much a new program gets for each word of its input.</summary>
    const long LeastRoom = 1 << 22, FirstGuess = 8;

    /// <summary>What the device says at times of its own choosing.</summary>
    sealed class Signals
    {
        public volatile string? Lost;
        public volatile string? Error;
    }

    sealed class Buffer
    {
        public nint Handle;
        public ulong Size;
    }

    /// <summary>What a heap in some number of windows needs.</summary>
    sealed record Views(nint Layout, nint PipelineLayout, Dictionary<string, nint> Commands);

    sealed record Prepared(GpuRecording Recording, Buffer Script, Views Views, int Windows, IReadOnlyList<nint> Pipelines, uint Results);

    readonly WebGpuLibrary library;
    readonly Native native;
    readonly Signals signals = new();
    readonly GCHandle signalsHandle;
    readonly nint device;
    readonly nint queue;
    readonly nint secondLayout;
    readonly nint times;
    readonly long mostWords;
    readonly uint alignment;
    readonly int windowBits;
    readonly Dictionary<int, Views> views = [];
    readonly Dictionary<(ParallelProgram, bool, int, int, int, uint, int, int), Prepared> programs = [];
    readonly Dictionary<(ParallelProgram, bool), uint> results = [];

    readonly int firstRounds;
    readonly Dictionary<ParallelProgram, int> rounds = [];

    /// <summary>The most rounds that a program may have without the host being asked. Fewer are recorded once it is known how many it takes.</summary>
    readonly Dictionary<ParallelProgram, int> granted = [];

    readonly Dictionary<(ParallelProgram, int), IReadOnlyList<nint>> kernels = [];
    /// <summary>How many words of memory a program took for each word of its input.</summary>
    readonly Dictionary<ParallelProgram, double> learned = [];
    readonly Buffer heap = new(), state = new(), arguments = new(), result = new(), answer = new(), resolved = new();

    public GpuSession(WebGpuLibrary library, Native native, WebGpuLibrary.AdapterChoice choice, int firstRounds, int mostBits)
    {
        this.firstRounds = firstRounds;
        (this.library, this.native) = (library, native);
        signalsHandle = GCHandle.Alloc(signals);
        var adapter = library.RequestAdapter(choice);
        if (adapter == 0) throw new DeviceLostException("The device is no longer there.");
        var limits = new Native.Limits();
        native.AdapterGetLimits(adapter, &limits);
        limits.Next = null;
        var timestamps = 9;
        var hasTimes = native.AdapterHasFeature(adapter, timestamps) != 0;
        var description = new Native.DeviceDescriptor
        {
            FeatureCount = hasTimes ? 1u : 0,
            Features = &timestamps,
            Limits = &limits,
            Lost = new()
            {
                Mode = Native.AllowSpontaneous,
                Callback = (nint)(delegate* unmanaged<nint*, int, Native.StringView, void*, void*, void>)&OnLost,
                First = (void*)GCHandle.ToIntPtr(signalsHandle),
            },
            Error = new()
            {
                Callback = (nint)(delegate* unmanaged<nint*, int, Native.StringView, void*, void*, void>)&OnError,
                First = (void*)GCHandle.ToIntPtr(signalsHandle),
            },
        };
        var completions = new Native.Completion[1];
        var opened = GCHandle.Alloc(completions);
        fixed (byte* unchecked_ = "skip_validation\0"u8)
        {
            // A library that is not Dawn may refuse a switch that it does not know, and then gets none.
            var name = unchecked_;
            var switches = new Native.Switches { Chain = new() { Type = Native.Switches.Type }, OnCount = 1, On = &name };
            description.Next = library.IsChecked ? null : &switches;
            library.Wait(native.AdapterRequestDevice(adapter, &description, Native.Gives(opened, 0)));
            description.Next = null;
            if (completions[0].Status != Native.Success && !library.IsChecked) library.Wait(native.AdapterRequestDevice(adapter, &description, Native.Gives(opened, 0)));
        }

        opened.Free();
        native.AdapterRelease(adapter);
        if (completions[0].Status != Native.Success) throw new DeviceLostException($"The device could not be opened. {completions[0].Message}");
        device = completions[0].Handle;
        queue = native.DeviceGetQueue(device);

        windowBits = Math.Min(BitOperations.Log2(limits.MaxStorageBufferBindingSize / 4), mostBits);
        var windows = Math.Min(Windows.Most, (int)limits.MaxStorageBuffersPerShaderStage - Windows.FirstBinding);
        mostWords = Math.Min((long)Math.Max(1, windows) << windowBits, (long)Math.Min(limits.MaxBufferSize / 4, 1u << 31));
        alignment = limits.MinStorageBufferOffsetAlignment / 4;
        secondLayout = Layout([(3, false)]);
        if (hasTimes)
        {
            var queries = new Native.QuerySetDescriptor { Type = 2, Count = 2 * MostPasses };
            times = native.DeviceCreateQuerySet(device, &queries);
        }

        ViewsOf(1);
    }

    /// <summary>The commands and the layouts for a heap in so many windows.</summary>
    Views ViewsOf(int windows)
    {
        if (views.TryGetValue(windows, out var known)) return known;
        var first = Layout([(3, false), (3, false), (4, true), .. Enumerable.Repeat((3, false), windows - 1)]);
        var layouts = stackalloc nint[2] { first, secondLayout };
        var layout = new Native.PipelineLayoutDescriptor { LayoutCount = 2, Layouts = layouts };
        var result = new Views(first, native.DeviceCreatePipelineLayout(device, &layout), []);
        var made = Pipelines(GpuCommands.All, windows, result.PipelineLayout);
        for (var i = 0; i < made.Count; i++) result.Commands.Add(GpuCommands.All[i], made[i]);
        return views[windows] = result;
    }

    public bool IsLost => signals.Lost is not null;

    public int Submissions { get; private set; }

    public void Destroy() => native.DeviceDestroy(device);

    [UnmanagedCallersOnly]
    static void OnLost(nint* device, int reason, Native.StringView message, void* signals, void* _) =>
        ((Signals)GCHandle.FromIntPtr((nint)signals).Target!).Lost = $"The device was lost. {message}";

    [UnmanagedCallersOnly]
    static void OnError(nint* device, int type, Native.StringView message, void* signals, void* _)
    {
        const int OutOfMemory = 3;
        var target = (Signals)GCHandle.FromIntPtr((nint)signals).Target!;

        // Other programs use the card too. Giving up everything on it is the best chance for the next run.
        if (type == OutOfMemory) target.Lost ??= $"The device has no memory left. {message}";
        else target.Error ??= message.ToString();
    }

    static Native.Completion[] Complete(int count, Action<GCHandle> start)
    {
        var completions = new Native.Completion[count];
        var handle = GCHandle.Alloc(completions);
        try
        {
            start(handle);
        }
        finally
        {
            handle.Free();
        }

        return completions;
    }

    nint Layout((int Type, bool IsDynamic)[] bindings)
    {
        var entries = stackalloc Native.BindGroupLayoutEntry[bindings.Length];
        for (var i = 0; i < bindings.Length; i++)
            entries[i] = new()
            {
                Binding = (uint)i,
                Visibility = 4,
                Buffer = new() { Type = bindings[i].Type, HasDynamicOffset = bindings[i].IsDynamic ? 1u : 0 },
            };
        var description = new Native.BindGroupLayoutDescriptor { EntryCount = (nuint)bindings.Length, Entries = entries };
        return native.DeviceCreateBindGroupLayout(device, &description);
    }

    /// <summary>Has the driver translate kernels, as many at a time as the library sees fit.</summary>
    IReadOnlyList<nint> Pipelines(IReadOnlyList<string> written, int windows, nint layout)
    {
        IReadOnlyList<string> texts = [.. written.Select(t => Windows.In(t, windows, windowBits))];
        var completions = Complete(texts.Count, handle =>
        {
            var futures = new ulong[texts.Count];
            fixed (byte* main = "main"u8)
            {
                for (var i = 0; i < texts.Count; i++)
                {
                    var bytes = Encoding.UTF8.GetBytes(texts[i]);
                    fixed (byte* code = bytes)
                    {
                        const int Wgsl = 2;
                        var source = new Native.ShaderSource { Chain = new() { Type = Wgsl }, Code = new() { Data = code, Length = (nuint)bytes.Length } };
                        var module = new Native.ShaderModuleDescriptor { Next = &source };
                        var shader = native.DeviceCreateShaderModule(device, &module);
                        var description = new Native.ComputePipelineDescriptor { Layout = layout, Module = shader, EntryPoint = new() { Data = main, Length = 4 } };
                        futures[i] = native.DeviceCreateComputePipelineAsync(device, &description, Native.Gives(handle, i));
                        native.ShaderModuleRelease(shader);
                    }
                }
            }

            foreach (var future in futures) library.Wait(future);
        });
        ThrowIfLost();
        for (var i = 0; i < texts.Count; i++)
            if (completions[i].Status != Native.Success)
                throw new InvalidOperationException($"A kernel was rejected. {signals.Error} {completions[i].Message}\n{texts[i]}");
        return [.. completions.Select(c => c.Handle)];
    }

    void ThrowIfLost()
    {
        if (signals.Lost is { } message) throw new DeviceLostException(message);
    }

    /// <summary>
    /// Makes a buffer at least so large, unless it already is. One that is far too large is replaced, so that a large
    /// run does not keep the card's memory from everyone else for as long as the device is open.
    /// </summary>
    void Reserve(Buffer buffer, ulong size, ulong usage)
    {
        if (buffer.Size >= size && (buffer.Size / 4 <= size || buffer.Size <= LittleRoom)) return;
        Free(buffer);
        buffer.Handle = NewBuffer(size, usage);
        buffer.Size = size;
    }

    nint NewBuffer(ulong size, ulong usage)
    {
        var description = new Native.BufferDescriptor { Size = size, Usage = usage };
        var handle = native.DeviceCreateBuffer(device, &description);
        ThrowIfLost();
        return handle;
    }

    void Free(Buffer buffer)
    {
        if (buffer.Handle == 0) return;
        native.BufferDestroy(buffer.Handle);
        native.BufferRelease(buffer.Handle);
        (buffer.Handle, buffer.Size) = (0, 0);
    }

    void Write<T>(nint buffer, long word, ReadOnlySpan<T> values) where T : unmanaged
    {
        fixed (T* data = values) native.QueueWriteBuffer(queue, buffer, (ulong)word * 4, data, (nuint)(values.Length * sizeof(T)));
    }

    Prepared Prepare(ParallelProgram program, bool capture, int longest, long room, int digitsFrom)
    {
        var recorded = rounds.GetValueOrDefault(program, firstRounds);

        // Runs of about the same size have the same recording.
        var doublings = BitOperations.Log2((uint)longest) + 1;
        var windows = (int)((room + (1L << windowBits) - 1) >> windowBits);
        room = (long)BitOperations.RoundUpToPowerOf2((ulong)room);
        var given = results.GetValueOrDefault((program, capture), FewestResults);
        var key = (program, capture, recorded, doublings, BitOperations.Log2((ulong)room), given, digitsFrom, windows);
        if (programs.TryGetValue(key, out var known)) return known;
        var view = ViewsOf(windows);
        if (!kernels.TryGetValue((program, windows), out var made)) kernels[(program, windows)] = made = Pipelines(program.WebGpu, windows, view.PipelineLayout);
        var recording = new GpuRecording(program.WebGpuSchedule, capture, (int)alignment, room, given, recorded, doublings, digitsFrom);
        var script = new Buffer();
        Reserve(script, (ulong)recording.Script.Length * 4, Storage | CopyTarget);
        Write<uint>(script.Handle, 0, recording.Script);
        return programs[key] = new(recording, script, view, windows, made, given);
    }

    public DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options, int digitsFrom, Action? afterSubmit)
    {
        Submissions = 0;
        signals.Error = null;
        var schedule = program.WebGpuSchedule;
        var longest = input.Tables.Select(t => t.Rows).Append(input.Bytes?.Length ?? 0).Max();
        var words = WordsOf(schedule, input);
        var allowed = Math.Min((options.Memory ?? UsualRoom) / 4, mostWords);
        var room = Math.Min(
            allowed,
            Math.Max(LeastRoom, (long)(Math.Max(words, 1) * learned.GetValueOrDefault(program, FirstGuess))));
        if (words > room) return new(RunStatus.NeedsMoreRoom, $"The input alone needs {words * 4} bytes.", words * 4, []);
        var prepared = Prepare(program, options.Capture, longest, room, digitsFrom);
        var recording = prepared.Recording;

        var initial = new uint[recording.StateSize];
        PlaceInputs(schedule, recording, input, initial);
        initial[GpuState.Room] = (uint)room;

        Reserve(heap, (ulong)room * 4, Storage | CopySource | CopyTarget);
        Reserve(state, (ulong)initial.Length * 4, Storage | CopySource | CopyTarget);
        Reserve(arguments, (ulong)recording.Works * 12, Storage | Indirect);
        Reserve(result, prepared.Results * 4, Storage | CopySource);
        Reserve(resolved, MostPasses * 16, QueryResolve | CopySource);
        var stateBytes = ((ulong)initial.Length * 4 + 7) / 8 * 8;
        var answerSize = stateBytes + MostPasses * 16 + prepared.Results * 4;
        Reserve(answer, answerSize, MapRead | CopyTarget);

        WriteInputs(schedule, recording, input, initial);
        Write<uint>(state.Handle, 0, initial);
        var passes = Submit(prepared, initial.Length, stateBytes);
        afterSubmit?.Invoke();

        var finished = Read<DeviceResult?>(answer.Handle, answerSize, answers =>
        {
            var bytes = (byte*)answers;
            var final = new ReadOnlySpan<uint>(bytes, initial.Length);
            var costs = Costs(schedule, final, passes, new(bytes + stateBytes, passes.Count * 2));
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
            var columns = final[GpuState.Published] != 0
                ? Outputs(schedule, recording, final, bytes + stateBytes + MostPasses * 16)
                : Download(schedule, recording, final);
            var ends = new ReadOnlySpan<ulong>(bytes + stateBytes, passes.Count * 2);
            return new(RunStatus.Done, null, most * 4, costs)
            {
                Computation = ends.Length > 0 && ends[^1] > ends[0] ? TimeSpan.FromMicroseconds((ends[^1] - ends[0]) / 1000.0) : default,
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

    void WriteInputs(Schedule schedule, GpuRecording recording, InputColumns input, uint[] state)
    {
        var position = 0;
        foreach (var table in schedule.Inputs)
        {
            if (schedule.Columns[table.Columns[0]] == 'b')
            {
                WriteBytes(state[recording.Slot(table.Columns[0])], input.Bytes!);
                continue;
            }

            var rows = input.Tables[position++];
            if (rows.Rows == 0) continue;
            for (var i = 0; i < table.Columns.Length; i++)
            {
                var place = (long)state[recording.Slot(table.Columns[i])];
                if (rows[i] is byte[] small) WriteBytes(place, small.AsSpan(0, rows.Rows));
                else if (rows[i] is long[] wide) Write<long>(heap.Handle, place, wide.AsSpan(0, rows.Rows));
                else Write<int>(heap.Handle, place, ((int[])rows[i]).AsSpan(0, rows.Rows));
            }
        }
    }

    /// <summary>Writes bytes to whole words of the heap.</summary>
    void WriteBytes(long place, ReadOnlySpan<byte> bytes)
    {
        var whole = bytes.Length / 4 * 4;
        if (whole > 0) Write(heap.Handle, place, bytes[..whole]);
        if (whole == bytes.Length) return;
        Span<byte> rest = stackalloc byte[4];
        rest.Clear();
        bytes[whole..].CopyTo(rest);
        Write<byte>(heap.Handle, place + whole / 4, rest);
    }

    nint Group(nint layout, ReadOnlySpan<(nint Buffer, ulong Offset, ulong Size)> buffers)
    {
        var entries = stackalloc Native.BindGroupEntry[buffers.Length];
        for (var i = 0; i < buffers.Length; i++) entries[i] = new() { Binding = (uint)i, Buffer = buffers[i].Buffer, Offset = buffers[i].Offset, Size = buffers[i].Size };
        var description = new Native.BindGroupDescriptor { Layout = layout, EntryCount = (nuint)buffers.Length, Entries = entries };
        return native.DeviceCreateBindGroup(device, &description);
    }

    /// <summary>Submits everything at once, and returns which rule each timed pass belongs to.</summary>
    List<int> Submit(Prepared prepared, int stateWords, ulong stateBytes)
    {
        var recording = prepared.Recording;
        var window = 4UL << windowBits;
        (nint, ulong, ulong) WindowAt(int i) => (heap.Handle, (ulong)i * window, Math.Min(heap.Size - (ulong)i * window, window));
        var first = Group(prepared.Views.Layout,
        [
            WindowAt(0), (state.Handle, 0, state.Size), (prepared.Script.Handle, 0, (ulong)recording.PartSize * 4),
            .. Enumerable.Range(1, prepared.Windows - 1).Select(WindowAt),
        ]);
        var toArguments = Group(secondLayout, [(arguments.Handle, 0, arguments.Size)]);
        var toResult = Group(secondLayout, [(result.Handle, 0, result.Size)]);
        var encoder = native.DeviceCreateCommandEncoder(device, null);
        var passes = new List<int>();
        nint pass = 0, second = 0, pipeline = 0;

        // With too many passes to time each, only the whole is timed.
        var isTimed = times != 0;
        var isDivided = isTimed && Passes(recording.Steps) <= MostPasses;
        foreach (var step in recording.Steps)
        {
            if (pass == 0 || (isDivided && passes[^1] != step.Rule))
            {
                EndPass();
                var writes = new Native.TimestampWrites { QuerySet = times, Beginning = (uint)passes.Count * 2, End = (uint)passes.Count * 2 + 1 };
                var description = new Native.ComputePassDescriptor { Timestamps = isTimed ? &writes : null };
                pass = native.EncoderBeginComputePass(encoder, &description);
                passes.Add(isDivided ? step.Rule : -1);
                (second, pipeline) = (0, 0);
            }

            var wanted = step.Command is { } command ? prepared.Views.Commands[command] : prepared.Pipelines[step.Kernel];
            if (wanted != pipeline) native.PassSetPipeline(pass, pipeline = wanted);
            var offset = (uint)step.Script * 4;
            native.PassSetBindGroup(pass, 0, first, 1, &offset);

            // A kernel may not be able to write the arguments that say how much it does.
            var other = step.Work < 0 ? toArguments : toResult;
            if (other != second) native.PassSetBindGroup(pass, 1, second = other, 0, null);
            if (step.Work < 0) native.PassDispatch(pass, 1, 1, 1);
            else native.PassDispatchIndirect(pass, arguments.Handle, (ulong)step.Work * 12);
        }

        EndPass();
        native.EncoderCopyBuffer(encoder, state.Handle, 0, answer.Handle, 0, (ulong)stateWords * 4);
        if (isTimed)
        {
            native.EncoderResolveQuerySet(encoder, times, 0, (uint)passes.Count * 2, resolved.Handle, 0);
            native.EncoderCopyBuffer(encoder, resolved.Handle, 0, answer.Handle, stateBytes, (ulong)passes.Count * 16);
        }

        native.EncoderCopyBuffer(encoder, result.Handle, 0, answer.Handle, stateBytes + MostPasses * 16, prepared.Results * 4);
        Submit(encoder);
        native.BindGroupRelease(first);
        native.BindGroupRelease(toArguments);
        native.BindGroupRelease(toResult);
        return isTimed ? passes : [];

        void EndPass()
        {
            if (pass == 0) return;
            native.PassEnd(pass);
            native.PassRelease(pass);
        }
    }

    static uint Passes(IReadOnlyList<GpuStep> steps)
    {
        var passes = 1u;
        for (var i = 1; i < steps.Count; i++)
            if (steps[i].Rule != steps[i - 1].Rule)
                passes++;
        return passes;
    }

    void Submit(nint encoder)
    {
        var buffer = native.EncoderFinish(encoder, null);
        native.EncoderRelease(encoder);
        native.QueueSubmit(queue, 1, &buffer);
        native.CommandBufferRelease(buffer);
        Submissions++;
    }

    /// <summary>Waits for a buffer and looks at it.</summary>
    T Read<T>(nint buffer, ulong size, Func<nint, T> look)
    {
        var completions = Complete(1, handle => library.Wait(native.BufferMapAsync(buffer, 1, 0, (nuint)size, Native.Finishes(handle))));
        ThrowIfLost();
        if (signals.Error is { } error) throw new InvalidOperationException($"WebGPU rejected the run. {error}");
        if (completions[0].Status != Native.Success) throw new DeviceLostException($"The device gave no answer. {completions[0].Message}");
        try
        {
            return look((nint)native.BufferGetConstMappedRange(buffer, 0, (nuint)size));
        }
        finally
        {
            native.BufferUnmap(buffer);
        }
    }

    /// <summary>Copies outputs out of the heap that were too large to come with the submission.</summary>
    Dictionary<int, Array> Download(Schedule schedule, GpuRecording recording, ReadOnlySpan<uint> state)
    {
        var size = 0UL;
        foreach (var output in recording.Outputs) size += (ulong)state[output.Rows] * (uint)output.WordsPerRow * 4;
        var target = NewBuffer(size, MapRead | CopyTarget);
        var encoder = native.DeviceCreateCommandEncoder(device, null);
        var at = 0UL;
        foreach (var output in recording.Outputs)
        {
            var length = (ulong)state[output.Rows] * (uint)output.WordsPerRow * 4;
            if (length > 0) native.EncoderCopyBuffer(encoder, heap.Handle, (ulong)state[output.Slot] * 4, target, at, length);
            at += length;
        }

        Submit(encoder);
        try
        {
            var final = state.ToArray();
            return Read(target, size, bytes => Outputs(schedule, recording, final, (byte*)bytes));
        }
        finally
        {
            native.BufferRelease(target);
        }
    }

    /// <summary>The columns of the outputs, which follow one another.</summary>
    static Dictionary<int, Array> Outputs(Schedule schedule, GpuRecording recording, ReadOnlySpan<uint> state, byte* bytes)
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

    static IReadOnlyList<RuleCost> Costs(Schedule schedule, ReadOnlySpan<uint> state, List<int> passes, ReadOnlySpan<ulong> times)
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

    public void Dispose()
    {
        foreach (var buffer in (Buffer[])[heap, state, arguments, result, answer, resolved, .. programs.Values.Select(p => p.Script)]) Free(buffer);
        foreach (var pipeline in views.Values.SelectMany(v => v.Commands.Values).Concat(kernels.Values.SelectMany(k => k))) native.PipelineRelease(pipeline);
        if (times != 0) native.QuerySetRelease(times);
        foreach (var view in views.Values)
        {
            native.PipelineLayoutRelease(view.PipelineLayout);
            native.BindGroupLayoutRelease(view.Layout);
        }

        native.BindGroupLayoutRelease(secondLayout);
        native.QueueRelease(queue);
        native.DeviceDestroy(device);
        native.DeviceRelease(device);
        signalsHandle.Free();
    }
}
