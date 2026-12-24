using System.Collections.Concurrent;
using System.Diagnostics;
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
        lock (turn)
        {
            WhilePreparing?.Invoke();
            var start = Stopwatch.GetTimestamp();
            Renew();
            session ??= new(library, native, choice, FirstRounds, WindowBits);
            session.Translated(program);
            ready[program] = true;
            return Stopwatch.GetElapsedTime(start);
        }
    }

    /// <summary>A device that was lost is given up, with what was prepared on it.</summary>
    void Renew()
    {
        if (session is not { IsLost: true }) return;
        session.Dispose();
        session = null;
        ready.Clear();
    }

    internal override Backend Backend => Backend.WebGpu;

    internal override bool RunsSolutions => true;

    internal override bool Has(ParallelProgram program) => program.WebGpuSchedule.Commands is not [Unsupported];

    internal override DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options)
    {
        lock (turn)
        {
            Renew();
            try
            {
                var opened = TimeSpan.Zero;
                if (session is null)
                {
                    var start = Stopwatch.GetTimestamp();
                    session ??= new(library, native, choice, FirstRounds, WindowBits);
                    opened = Stopwatch.GetElapsedTime(start);
                }
                session.Preparing = default;
                var result = session.Run(program, input, options, DigitsFrom, AfterSubmit);
                Submissions = session.Submissions;
                ready[program] = true;
                return result with { Preparation = opened + session.Preparing };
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

/// <summary>What Canopy keeps on a device from one run to the next. After the device is lost, a new one is needed.</summary>
sealed unsafe partial class GpuSession : IDisposable
{
    const ulong MapRead = 1, CopySource = 4, CopyTarget = 8, Storage = 0x80, Indirect = 0x100, QueryResolve = 0x200;

    const uint MostPasses = 2048;

    /// <summary>A buffer of so many bytes is kept even if a run needs far less.</summary>
    const ulong LittleRoom = 1 << 24;

    /// <summary>What the device says at times of its own choosing.</summary>
    sealed class Signals
    {
        public volatile string? Lost;
        public volatile string? Error;
    }

    public sealed class Buffer
    {
        public nint Handle;
        public ulong Size;
    }

    /// <summary>What a heap in some number of windows needs.</summary>
    public sealed record Views(nint Layout, nint PipelineLayout, Dictionary<string, nint> Commands);

    public sealed record Loaded(Buffer Script, Views Views, int Windows, IReadOnlyList<nint> Pipelines);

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
    readonly bool takesThreads;
    readonly bool hasSubgroups;
    readonly int windowBits;
    readonly Dictionary<int, Views> views = [];

    readonly Dictionary<(ParallelProgram, int), IReadOnlyList<nint>> kernels = [];
    readonly Buffer heap = new(), state = new(), arguments = new(), result = new(), answer = new(), resolved = new();

    public GpuSession(WebGpuLibrary library, Native native, WebGpuLibrary.AdapterChoice choice, int firstRounds, int mostBits)
    {
        (this.library, this.native, this.firstRounds) = (library, native, firstRounds);
        signalsHandle = GCHandle.Alloc(signals);
        var adapter = library.RequestAdapter(choice);
        if (adapter == 0) throw new DeviceLostException("The device is no longer there.");
        var limits = new Native.Limits();
        native.AdapterGetLimits(adapter, &limits);
        limits.Next = null;
        // Several threads may use the device at once, if the library lets them.
        // Threads of a subgroup can work together, if there are enough of them for a group to have room for all of its subgroups.
        const int Timestamps = 9, Subgroups = 0x12, ManyThreads = 0x50004, FewestInSubgroup = 8;
        var info = new Native.AdapterInfo();
        native.AdapterGetInfo(adapter, &info);
        hasSubgroups = info.SubgroupMinSize >= FewestInSubgroup && native.AdapterHasFeature(adapter, Subgroups) != 0;
        native.AdapterInfoFreeMembers(info);
        var hasTimes = native.AdapterHasFeature(adapter, Timestamps) != 0;
        takesThreads = native.AdapterHasFeature(adapter, ManyThreads) != 0;
        var features = stackalloc int[3];
        var count = 0u;
        if (hasTimes) features[count++] = Timestamps;
        if (takesThreads) features[count++] = ManyThreads;
        if (hasSubgroups) features[count++] = Subgroups;
        var description = new Native.DeviceDescriptor
        {
            FeatureCount = count,
            Features = features,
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
        Native.Completion opened;
        fixed (byte* unchecked_ = "skip_validation\0"u8)
        {
            // A library that is not Dawn may refuse a switch that it does not know, and then gets none.
            var name = unchecked_;
            var switches = new Native.Switches { Chain = new() { Type = Native.Switches.Type }, OnCount = 1, On = &name };
            var cache = library.Cache?.Descriptor ?? default;
            void* kept = library.Cache is null ? null : &cache;
            switches.Chain.Next = kept;
            description.Next = library.IsChecked ? kept : &switches;
            opened = Ask(&description);
            if (opened.Status != Native.Success && description.Next != null)
            {
                description.Next = null;
                opened = Ask(&description);
            }
        }

        native.AdapterRelease(adapter);
        if (opened.Status != Native.Success) throw new DeviceLostException($"The device could not be opened. {opened.Message}");
        device = opened.Handle;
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

        Native.Completion Ask(Native.DeviceDescriptor* description) =>
            library.Complete(1, handle => library.Wait(native.AdapterRequestDevice(adapter, description, Native.Gives(handle, 0))))[0];
    }

    /// <summary>The commands and the layouts for a heap in so many windows.</summary>
    Views ViewsOf(int windows)
    {
        if (views.TryGetValue(windows, out var known)) return known;
        var first = Layout([(3, false), (3, false), (4, true), .. Enumerable.Repeat((3, false), windows - 1)]);
        var layouts = stackalloc nint[2] { first, secondLayout };
        var layout = new Native.PipelineLayoutDescriptor { LayoutCount = 2, Layouts = layouts };
        var result = new Views(first, native.DeviceCreatePipelineLayout(device, &layout), []);
        IReadOnlyList<string> commands = hasSubgroups ? [.. GpuCommands.All, .. GpuCommands.WithSubgroups] : GpuCommands.All;
        var made = Pipelines(commands, windows, result.PipelineLayout);
        for (var i = 0; i < made.Count; i++) result.Commands.Add(commands[i], made[i]);
        return views[windows] = result;
    }

    public bool IsLost => signals.Lost is not null;

    /// <summary>Through how many bindings kernels see a heap of so many words.</summary>
    int WindowsOf(long room) => (int)((room + (1L << windowBits) - 1) >> windowBits);

    /// <summary>How long the last run had kernels translated and recordings made.</summary>
    public TimeSpan Preparing { get; set; }

    /// <summary>Has a program's kernels translated for a heap that one window covers, if they are not.</summary>
    public void Translated(ParallelProgram program)
    {
        var view = ViewsOf(1);
        if (!kernels.ContainsKey((program, 1))) kernels[(program, 1)] = Pipelines([.. program.WebGpu], 1, view.PipelineLayout);
    }

    Loaded Make(ParallelProgram program, GpuRecording recording, int windows)
    {
        var view = ViewsOf(windows);
        if (!kernels.TryGetValue((program, windows), out var made)) kernels[(program, windows)] = made = Pipelines([.. program.WebGpu], windows, view.PipelineLayout);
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
            foreach (var pipeline in kernels[key]) native.PipelineRelease(pipeline);
            kernels.Remove(key);
        }
    }

    /// <summary>Runs everything at once, with the inputs where the state says.</summary>
    DeviceResult? Execute(Prepared prepared, Schedule schedule, InputColumns input, uint[] initial, long room, Action? afterSubmit, Finish finish)
    {
        signals.Error = null;
        var recording = prepared.Recording;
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
        return Read(answer.Handle, answerSize, answers =>
        {
            var bytes = (byte*)answers;
            return finish(new(bytes, initial.Length), passes, new(bytes + stateBytes, passes.Count * 2), bytes + stateBytes + MostPasses * 16);
        });
    }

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

    /// <summary>
    /// Has the driver translate kernels, over all cores if the library lets threads use the device together. Asked for
    /// later answers it would do so itself, but Dawn gives that few threads.
    /// </summary>
    IReadOnlyList<nint> Pipelines(IReadOnlyList<string> written, int windows, nint layout)
    {
        IReadOnlyList<string> texts = [.. written.Select(t => Windows.In(t, windows, windowBits))];
        if (takesThreads)
        {
            signals.Error = null;
            var made = new nint[texts.Count];

            // Some take a hundred times as long as others, so threads take one at a time.
            var each = Partitioner.Create(Enumerable.Range(0, texts.Count), EnumerablePartitionerOptions.NoBuffering);
            System.Threading.Tasks.Parallel.ForEach(each, i => Translate(texts[i], layout, description => made[i] = native.DeviceCreateComputePipeline(device, (Native.ComputePipelineDescriptor*)description)));
            ThrowIfLost();
            if (signals.Error is null && !made.Contains(0)) return made;

            // Asked for later answers, the library says which kernel it rejects.
            foreach (var pipeline in made.Where(m => m != 0)) native.PipelineRelease(pipeline);
        }

        var completions = library.Complete(texts.Count, handle =>
        {
            var futures = new ulong[texts.Count];
            for (var i = 0; i < texts.Count; i++)
                Translate(texts[i], layout, description => futures[i] = native.DeviceCreateComputePipelineAsync(device, (Native.ComputePipelineDescriptor*)description, Native.Gives(handle, i)));
            foreach (var future in futures) library.Wait(future);
        });
        ThrowIfLost();
        for (var i = 0; i < texts.Count; i++)
            if (completions[i].Status != Native.Success)
                throw new InvalidOperationException($"A kernel was rejected. {signals.Error} {completions[i].Message}\n{texts[i]}");
        return [.. completions.Select(c => c.Handle)];
    }

    /// <summary>Asks for one kernel.</summary>
    void Translate(string text, nint layout, Action<nint> ask)
    {
        const int Wgsl = 2;
        var bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* main = "main"u8, code = bytes)
        {
            var source = new Native.ShaderSource { Chain = new() { Type = Wgsl }, Code = new() { Data = code, Length = (nuint)bytes.Length } };
            var module = new Native.ShaderModuleDescriptor { Next = &source };
            var shader = native.DeviceCreateShaderModule(device, &module);
            var description = new Native.ComputePipelineDescriptor { Layout = layout, Module = shader, EntryPoint = new() { Data = main, Length = 4 } };
            ask((nint)(&description));
            native.ShaderModuleRelease(shader);
        }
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
        var first = Group(prepared.Kernels.Views.Layout,
        [
            WindowAt(0), (state.Handle, 0, state.Size), (prepared.Kernels.Script.Handle, 0, (ulong)recording.PartSize * 4),
            .. Enumerable.Range(1, prepared.Kernels.Windows - 1).Select(WindowAt),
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

            var wanted = step.Command is { } command ? prepared.Kernels.Views.Commands[command] : prepared.Kernels.Pipelines[step.Kernel];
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
        var completions = library.Complete(1, handle => library.Wait(native.BufferMapAsync(buffer, 1, 0, (nuint)size, Native.Finishes(handle))));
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
    Dictionary<int, Array> Fetch(Schedule schedule, GpuRecording recording, ReadOnlySpan<uint> state)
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

    public void Dispose()
    {
        foreach (var buffer in (Buffer[])[heap, state, arguments, result, answer, resolved, .. programs.Values.Select(p => p.Kernels).Select(k => k.Script)]) Free(buffer);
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

        // What the library still does for the device keeps it, and it says that it is lost when that ends.
        library.FreeLater(signalsHandle);
    }
}
