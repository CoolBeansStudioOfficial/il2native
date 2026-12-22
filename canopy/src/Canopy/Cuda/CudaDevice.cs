using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Canopy.Parallel;
using Canopy.WebGpu;

namespace Canopy.Cuda;

/// <summary>
/// NVIDIA's cards, used through their own driver. It has everything that <see cref="WebGpuLibrary"/> has and needs no
/// library, because the driver takes a whole run as one graph of steps.
/// </summary>
public sealed class CudaDriver : IDisposable
{
    readonly List<CudaDevice> devices = [];

    CudaDriver()
    {
    }

    /// <summary>The cards that the driver knows, or none if this computer has no such driver.</summary>
    public static unsafe CudaDriver Open()
    {
        var result = new CudaDriver();
        if (!NativeLibrary.TryLoad("nvcuda", out _) && !NativeLibrary.TryLoad("libcuda.so.1", out _)) return result;
        int count;
        if (Driver.Init(0) != 0 || Driver.DeviceGetCount(&count) != 0) return result;
        var name = stackalloc byte[256];
        for (var i = 0; i < count; i++)
        {
            int device;
            if (Driver.DeviceGet(&device, i) == 0 && Driver.DeviceGetName(name, 256, device) == 0) result.devices.Add(new(device, Marshal.PtrToStringUTF8((nint)name)! + " (CUDA)"));
        }

        return result;
    }

    public IReadOnlyList<Device> Devices => devices;

    public void Dispose()
    {
        foreach (var device in devices) device.Dispose();
    }
}

/// <summary>One of NVIDIA's cards. Runs on it take turns.</summary>
sealed class CudaDevice(int number, string name) : Device, IDisposable
{
    readonly Lock turn = new();
    CudaSession? session;

    public override string Name => name;

    /// <summary>How many rounds of a repeat are recorded until a run needed more. Set it before the first run.</summary>
    internal int FirstRounds { get; set; } = 64;

    internal override bool IsGpu => true;

    internal override bool RunsSolutions => true;

    internal override bool Has(ParallelProgram program) => program.WebGpuSchedule.Commands is not [Unsupported];

    internal override DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options)
    {
        lock (turn)
        {
            try
            {
                session ??= new(number, FirstRounds);
                return session.Run(program, input, options, GpuRecording.UsualDigitsFrom, null);
            }
            catch (DeviceLostException lost)
            {
                session?.Dispose();
                session = null;
                return new(RunStatus.DeviceLost, lost.Message, 0, []);
            }
        }
    }

    public void Dispose()
    {
        lock (turn) session?.Dispose();
        session = null;
    }
}

sealed unsafe class CudaSession : HeapSession<CudaSession.Loaded>, IDisposable
{
    /// <summary>The most threads that one of the card's processors has at a time, and the most blocks.</summary>
    const int ThreadsEach = 2048, BlocksEach = 32;

    /// <summary>The most parts of a run that are timed. What comes after that counts for the last one.</summary>
    const int MostTimed = 256;

    /// <summary>So many bytes are kept even if a run needs far less.</summary>
    const ulong LittleRoom = 1 << 24;

    sealed class Memory
    {
        public ulong Address;
        public ulong Size;
    }

    /// <summary>A run's steps, and the graph that the driver made of them for the memory that there was.</summary>
    public sealed class Loaded(IReadOnlyList<(nint Function, int GroupSize)> kernels)
    {
        public IReadOnlyList<(nint Function, int GroupSize)> Kernels => kernels;

        public ulong Script;

        /// <summary>The rule of each part of the run that is timed. Part i is between marks i and i + 1.</summary>
        public List<int> Timed = [];
        public nint Graph, Run;
        public (ulong, ulong, ulong, ulong) Memory;
    }

    readonly nint context;
    readonly int processors;
    readonly long mostWords;
    readonly Dictionary<string, (nint, int)> commands = [];
    readonly Dictionary<ParallelProgram, (IReadOnlyList<(nint, int)> Kernels, IReadOnlyList<nint> Modules)> programs = [];
    readonly Memory heap = new(), state = new(), arguments = new(), nothing = new();
    readonly List<nint> marks = [];

    /// <summary>The modules of the commands.</summary>
    readonly IReadOnlyList<nint> own;

    public CudaSession(int device, int firstRounds) : base(firstRounds)
    {
        const uint WaitsByLooking = 1;
        fixed (nint* made = &context) Check(Driver.ContextCreate(made, WaitsByLooking, device));
        int count;
        nuint memory;
        Check(Driver.DeviceGetAttribute(&count, Driver.SmCount, device));
        Check(Driver.DeviceTotalMemory(&memory, device));
        (processors, mostWords) = (count, (long)Math.Min(memory / 4, 1u << 31));
        var all = GpuCommands.All;
        (var kernels, own) = Translate(all);
        foreach (var (text, kernel) in all.Zip(kernels)) commands.Add(text, kernel);
        Reserve(nothing, 4096);
    }

    protected override long MostWords => mostWords;

    protected override int Alignment => 4;

    protected override bool HasResults => false;

    static void Check(int result, [CallerArgumentExpression(nameof(result))] string call = "")
    {
        if (result == Driver.NoMemory) throw new DeviceLostException("The card has no memory left.");
        if (result != 0) throw new DeviceLostException($"The card's driver reported error {result} for {call}.");
    }

    /// <summary>Has the driver translate kernels. It takes one module at a time, and much longer for many small ones.</summary>
    static (IReadOnlyList<(nint Function, int GroupSize)> Kernels, IReadOnlyList<nint> Modules) Translate(IReadOnlyList<string> texts)
    {
        const int ErrorLog = 5, ErrorLogSize = 6, Room = 4096, InModule = 64;
        var (made, modules) = (new List<(nint, int)>(), new List<nint>());
        var names = stackalloc int[2] { ErrorLog, ErrorLogSize };
        var log = stackalloc byte[Room];
        var values = stackalloc void*[2] { log, (void*)Room };
        foreach (var part in texts.Select((t, i) => (Text: t, Name: $"kernel{i}")).Chunk(InModule))
        {
            var kernels = part.AsParallel().AsOrdered().Select(k => PtxWriter.Write(k.Text, k.Name)).ToList();
            var code = PtxWriter.Header + string.Concat(kernels.Select(k => k.Text));
            nint module;
            log[0] = 0;
            fixed (byte* image = Encoding.ASCII.GetBytes(code + "\0"))
                if (Driver.ModuleLoad(&module, image, 2, names, values) != 0)
                    throw new InvalidOperationException($"A kernel was rejected. {Marshal.PtrToStringUTF8((nint)log)}\n{code}");
            modules.Add(module);
            for (var i = 0; i < part.Length; i++)
            {
                nint function;
                fixed (byte* name = Encoding.ASCII.GetBytes(part[i].Name + "\0")) Check(Driver.ModuleGetFunction(&function, module, name));
                made.Add((function, kernels[i].GroupSize));
            }
        }

        return (made, modules);
    }

    /// <summary>Makes memory at least so large. Much more than a run needs goes back to the card, where others may want it.</summary>
    void Reserve(Memory memory, ulong bytes)
    {
        if (memory.Size >= bytes && (memory.Size / 4 <= bytes || memory.Size <= LittleRoom)) return;
        if (memory.Address != 0) Check(Driver.Free(memory.Address));
        ulong address;
        (memory.Address, memory.Size) = (0, 0);
        Check(Driver.Allocate(&address, (nuint)bytes));
        (memory.Address, memory.Size) = (address, bytes);
    }

    static void Write<T>(ulong to, ReadOnlySpan<T> values) where T : unmanaged
    {
        if (values.Length == 0) return;
        fixed (T* data = values) Check(Driver.CopyToDevice(to, data, (nuint)values.Length * (nuint)sizeof(T)));
    }

    static T[] Read<T>(ulong from, int length) where T : unmanaged
    {
        var values = GC.AllocateUninitializedArray<T>(length);
        if (length > 0)
            fixed (T* data = values) Check(Driver.CopyToHost(data, from, (nuint)length * (nuint)sizeof(T)));
        return values;
    }

    protected override Loaded Make(ParallelProgram program, GpuRecording recording, int windows)
    {
        Check(Driver.ContextSetCurrent(context));
        if (!programs.TryGetValue(program, out var kernels)) programs[program] = kernels = Translate(program.WebGpu);
        var loaded = new Loaded(kernels.Kernels);
        var script = recording.Script;
        ulong address;
        Check(Driver.Allocate(&address, (nuint)script.Length * 4));
        loaded.Script = address;
        Write<uint>(address, script);
        return loaded;
    }

    /// <summary>
    /// Makes the graph of a recording. Each step has as many blocks as the card runs at a time, however much there is to do.
    /// </summary>
    void Connect(Loaded loaded, GpuRecording recording)
    {
        var memory = (heap.Address, heap.Size, state.Address, arguments.Address);
        if (loaded.Run != 0 && loaded.Memory == memory) return;
        Disconnect(loaded);
        nint graph, node, before = 0;
        Check(Driver.GraphCreate(&graph, 0));
        loaded.Timed = [];
        var values = stackalloc ulong[10];
        var parameters = stackalloc void*[11];
        var given = stackalloc uint[PtxWriter.WordsGiven];
        for (var i = 0; i < 10; i++) parameters[i] = &values[i];
        parameters[10] = given;
        var script = recording.Script;
        (values[0], values[1]) = (heap.Address, heap.Size / 4 - 1);
        (values[2], values[3]) = (state.Address, (ulong)recording.StateSize - 1);
        for (var i = 0; i < recording.Steps.Count; i++)
        {
            var step = recording.Steps[i];
            if (i == 0 || (step.Rule != loaded.Timed[^1] && loaded.Timed.Count < MostTimed)) before = Mark(loaded, graph, before, step.Rule);
            var (function, size) = step.Command is { } command ? commands[command] : loaded.Kernels[step.Kernel];
            var second = step.Work < 0 ? arguments : nothing;
            (values[4], values[5]) = (loaded.Script + (ulong)step.Script * 4, (ulong)recording.PartSize - 1);
            (values[6], values[7]) = (second.Address, second.Size / 4 - 1);
            (values[8], values[9]) = (state.Address + 4UL * (ulong)(recording.StateSize + i), step.Work < 0 ? 0 : arguments.Address + (ulong)step.Work * 12);
            for (var j = 0; j < PtxWriter.WordsGiven; j++) given[j] = step.Script + j < script.Length ? script[step.Script + j] : 0;
            var kernel = new Driver.KernelNode
            {
                Function = function, ThreadsX = (uint)size, ThreadsY = 1, ThreadsZ = 1,
                BlocksX = step.Work < 0 ? 1 : (uint)(processors * Math.Min(BlocksEach, ThreadsEach / size)), BlocksY = 1, BlocksZ = 1, Parameters = parameters,
            };
            Check(Driver.GraphAddKernel(&node, graph, &before, 1, &kernel));
            before = node;
        }

        Mark(loaded, graph, before, -1);
        loaded.Timed.RemoveAt(loaded.Timed.Count - 1);
        nint run;
        Check(Driver.GraphInstantiate(&run, graph, 0));
        (loaded.Graph, loaded.Run, loaded.Memory) = (graph, run, memory);
    }

    /// <summary>Adds a step that notes the time, where a part with another rule begins.</summary>
    nint Mark(Loaded loaded, nint graph, nint before, int rule)
    {
        if (marks.Count == loaded.Timed.Count)
        {
            nint mark;
            Check(Driver.EventCreate(&mark, 0));
            marks.Add(mark);
        }

        nint made;
        Check(Driver.GraphAddMark(&made, graph, &before, before == 0 ? 0u : 1, marks[loaded.Timed.Count]));
        loaded.Timed.Add(rule);
        return made;
    }

    protected override void Drop(Loaded kernels)
    {
        Check(Driver.ContextSetCurrent(context));
        Disconnect(kernels);
        Check(Driver.Free(kernels.Script));
    }

    protected override void Forget(ParallelProgram program)
    {
        if (programs.Remove(program, out var known))
            foreach (var module in known.Modules)
                Check(Driver.ModuleUnload(module));
    }

    static void Disconnect(Loaded loaded)
    {
        if (loaded.Run == 0) return;
        Check(Driver.GraphRunDestroy(loaded.Run));
        Check(Driver.GraphDestroy(loaded.Graph));
        (loaded.Run, loaded.Graph) = (0, 0);
    }

    protected override DeviceResult? Execute(Prepared prepared, Schedule schedule, InputColumns input, uint[] initial, long room, Action? afterSubmit, Finish finish)
    {
        Check(Driver.ContextSetCurrent(context));
        var recording = prepared.Recording;
        Reserve(heap, (ulong)room * 4);
        Reserve(state, (ulong)(initial.Length + recording.Steps.Count) * 4);
        Reserve(arguments, (ulong)recording.Works * 12);
        Connect(prepared.Kernels, recording);

        var position = 0;
        foreach (var table in schedule.Inputs)
        {
            ulong At(int column) => heap.Address + 4UL * initial[recording.Slot(column)];
            if (schedule.Columns[table.Columns[0]] == 'b')
            {
                Write<byte>(At(table.Columns[0]), input.Bytes!);
                continue;
            }

            var rows = input.Tables[position++];
            for (var i = 0; i < table.Columns.Length && rows.Rows > 0; i++)
                switch (rows[i])
                {
                    case byte[] small: Write<byte>(At(table.Columns[i]), small.AsSpan(0, rows.Rows)); break;
                    case long[] wide: Write<long>(At(table.Columns[i]), wide.AsSpan(0, rows.Rows)); break;
                    default: Write<int>(At(table.Columns[i]), ((int[])rows[i]).AsSpan(0, rows.Rows)); break;
                }
        }


        // How many groups of each step are taken comes after the state, and begins with none.
        Write<uint>(state.Address, [.. initial, .. new uint[recording.Steps.Count]]);
        Check(Driver.GraphLaunch(prepared.Kernels.Run, 0));
        Submissions++;
        afterSubmit?.Invoke();
        var final = Read<uint>(state.Address, initial.Length);

        // When each part began and ended, since the first.
        var parts = prepared.Kernels.Timed;
        var times = new ulong[2 * parts.Count];
        for (var i = 1; i <= parts.Count; i++)
        {
            float milliseconds;
            Check(Driver.EventElapsed(&milliseconds, marks[0], marks[i]));
            times[2 * i - 1] = (ulong)(milliseconds * 1e6);
            if (i < parts.Count) times[2 * i] = times[2 * i - 1];
        }

        return finish(final, parts, times, null);
    }

    /// <summary>Outputs go straight from the card to where the host keeps them.</summary>
    protected override Dictionary<int, Array> Fetch(Schedule schedule, GpuRecording recording, ReadOnlySpan<uint> state)
    {
        var sizes = schedule.Rules.Where(r => r.Bytes >= 0).ToDictionary(r => r.Bytes, r => GpuRecording.Rows(r.Rows));
        var columns = new Dictionary<int, Array>();
        foreach (var output in recording.Outputs)
        {
            var (from, rows) = (heap.Address + 4UL * state[output.Slot], (int)state[output.Rows]);
            columns[output.Column] = sizes.TryGetValue(output.Column, out var size) ? Read<byte>(from, (int)state[size]) : output.WordsPerRow == 2 ? Read<long>(from, rows) : Read<int>(from, rows);
        }

        return columns;
    }

    /// <summary>
    /// Gives everything back one by one, because the driver keeps what a context still has when it is destroyed. If the card
    /// is gone, none of that works, and nothing more can be done.
    /// </summary>
    public void Dispose()
    {
        Driver.ContextSetCurrent(context);
        foreach (var loaded in AllKernels)
        {
            Driver.GraphRunDestroy(loaded.Run);
            Driver.GraphDestroy(loaded.Graph);
            Driver.Free(loaded.Script);
        }

        foreach (var module in programs.Values.SelectMany(p => p.Modules).Concat(own)) Driver.ModuleUnload(module);
        foreach (var memory in (Memory[])[heap, state, arguments, nothing]) Driver.Free(memory.Address);
        foreach (var mark in marks) Driver.EventDestroy(mark);
        Driver.ContextDestroy(context);
    }
}
