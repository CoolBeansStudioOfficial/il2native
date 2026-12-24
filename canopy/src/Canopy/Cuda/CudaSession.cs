using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using Canopy.Parallel;

namespace Canopy.Cuda;

/// <summary>What Canopy keeps on a card from one run to the next: kernels, graphs, memory, and what it learned of how much of that programs need.</summary>
sealed unsafe class CudaSession : IDisposable
{
    /// <summary>The most threads and the most blocks that one of the card's processors has at a time.</summary>
    const int ThreadsEach = 2048, BlocksEach = 32;

    /// <summary>What a run may have if the host does not say, the least it gets, and how much of its input's size a new program gets.</summary>
    const long UsualRoom = 128 << 20, LeastRoom = 16 << 20, FirstGuess = 8;

    /// <summary>How many steps the kept graphs may have together. Each takes some memory that nobody sees.</summary>
    const int MostSteps = 1 << 14;

    sealed class Memory
    {
        public ulong Address;
        public ulong Size;
    }

    /// <summary>A program for the card. Its graph holds addresses, so it is made again when memory moves.</summary>
    sealed class Prepared(CudaRecording recording, int steps, ulong script)
    {
        public CudaRecording Recording => recording;

        public int Steps => steps;

        public ulong Script => script;

        public nint Graph, Run;
        public (ulong, ulong, ulong) Memory;
        public long LastUse;
    }

    readonly nint context;
    readonly int processors;
    readonly ulong mostRoom;
    readonly Dictionary<string, (nint Function, int Threads)> commands = [];
    readonly Dictionary<ParallelProgram, (IReadOnlyList<(nint, int)> Kernels, IReadOnlyList<nint> Modules)> kernels = [];
    readonly Dictionary<(ParallelProgram Program, bool Capture, bool IsLarge), Prepared> programs = [];

    /// <summary>How many bytes a program took for each byte of its input.</summary>
    readonly Dictionary<ParallelProgram, double> learned = [];
    readonly IReadOnlyList<nint> own;
    readonly Memory heap = new(), state = new(), counters = new(), status = new();
    ulong epoch;
    long uses;

    public CudaSession(int device)
    {
        const uint WaitsByLooking = 1;
        fixed (nint* made = &context) Check(Driver.ContextCreate(made, WaitsByLooking, device));
        int count;
        nuint memory;
        Check(Driver.DeviceGetAttribute(&count, Driver.SmCount, device));
        Check(Driver.DeviceTotalMemory(&memory, device));
        (processors, mostRoom) = (count, memory);
        (var translated, own) = Translate([.. CudaCommands.All.AsParallel().AsOrdered().Select(PtxWriter.Write)]);
        foreach (var (text, kernel) in CudaCommands.All.Zip(translated)) commands.Add(text, kernel);
    }

    static void Check(int result, [CallerArgumentExpression(nameof(result))] string call = "")
    {
        if (result == Driver.NoMemory) throw new DeviceLostException("The card has no memory left.");
        if (result != 0) throw new DeviceLostException($"The card's driver reported error {result} for {call}.");
    }

    /// <summary>
    /// Has the driver translate kernels, over all cores. It loads one module at a time however many threads ask, and
    /// would translate each while it loads it. Linking is not held up like that, and leaves only the loading.
    /// </summary>
    (IReadOnlyList<(nint Function, int Threads)> Kernels, IReadOnlyList<nint> Modules) Translate(IReadOnlyList<string> texts)
    {
        // Loading takes a few milliseconds for each module, so small programs do not get one for each core.
        const int LeastInModule = 1 << 16;
        var parts = new List<int>[Math.Clamp(texts.Sum(t => t.Length) / LeastInModule, 1, Environment.ProcessorCount)];
        var sizes = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++) parts[i] = [];
        foreach (var number in Enumerable.Range(0, texts.Count).OrderByDescending(i => texts[i].Length))
        {
            // The longest go first, each to the module with the least so far, so that all take about as long.
            var least = Array.IndexOf(sizes, sizes.Min());
            parts[least].Add(number);
            sizes[least] += texts[number].Length;
        }

        var (made, modules) = (new (nint, int)[texts.Count], new List<nint>());
        var joined = parts.Select(p => PtxWriter.Join([.. p.Select(i => texts[i])])).ToList();
        foreach (var ((image, (_, kernels)), numbers) in Linked([.. joined.Select(j => j.Module)]).Zip(joined).Zip(parts))
        {
            nint module;
            fixed (byte* data = image) Check(Driver.ModuleLoad(&module, data, 0, null, null));
            modules.Add(module);
            foreach (var ((called, threads), number) in kernels.Zip(numbers))
            {
                nint function;
                fixed (byte* name = Encoding.ASCII.GetBytes(called + "\0")) Check(Driver.ModuleGetFunction(&function, module, name));
                made[number] = (function, threads);
            }
        }

        return (made, modules);
    }

    IReadOnlyList<byte[]> Linked(IReadOnlyList<string> modules)
    {
        try
        {
            return [.. Partitioner.Create(modules, EnumerablePartitionerOptions.NoBuffering).AsParallel().AsOrdered().Select(Link)];
        }
        catch (AggregateException several)
        {
            // Whoever runs programs looks for what went wrong, not for where.
            ExceptionDispatchInfo.Throw(several.InnerExceptions[0]);
            throw;
        }
    }

    /// <summary>What the card runs for the text of a module.</summary>
    byte[] Link(string code)
    {
        const int ErrorLog = 5, ErrorLogSize = 6, Room = 8192, Text = 1;
        var names = stackalloc int[2] { ErrorLog, ErrorLogSize };
        var log = stackalloc byte[Room];
        var values = stackalloc void*[2] { log, (void*)Room };
        nint link, before;
        byte* image;
        nuint length;
        log[0] = 0;
        Check(Driver.ContextGetCurrent(&before));
        Check(Driver.ContextSetCurrent(context));
        try
        {
            Check(Driver.LinkCreate(2, names, values, &link));
            try
            {
                var text = Encoding.ASCII.GetBytes(code + "\0");
                fixed (byte* data = text)
                    if (Driver.LinkAdd(link, Text, data, (nuint)text.Length, null, 0, null, null) != 0 || Driver.LinkComplete(link, &image, &length) != 0)
                        throw new InvalidOperationException($"A kernel was rejected. {Marshal.PtrToStringUTF8((nint)log)}");
                return new ReadOnlySpan<byte>(image, (int)length).ToArray();
            }
            finally
            {
                _ = Driver.LinkDestroy(link);
            }
        }
        finally
        {
            _ = Driver.ContextSetCurrent(before);
        }
    }

    /// <summary>Makes memory at least so large. Much more than a run needs goes back to the card, where others may want it. Returns whether it is new.</summary>
    static bool Reserve(Memory memory, ulong bytes)
    {
        const ulong LittleRoom = 1 << 24;
        if (memory.Size >= bytes && (memory.Size / 4 <= bytes || memory.Size <= LittleRoom)) return false;
        if (memory.Address != 0) Check(Driver.Free(memory.Address));
        ulong address;
        (memory.Address, memory.Size) = (0, 0);
        Check(Driver.Allocate(&address, (nuint)bytes));
        (memory.Address, memory.Size) = (address, bytes);
        return true;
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

    /// <param name="isLarge">Whether there are so many rows that its graph has more ways to group them. Few would wait for the kernels of those.</param>
    Prepared Prepare(ParallelProgram program, bool capture, bool isLarge)
    {
        uses++;
        if (programs.TryGetValue((program, capture, isLarge), out var known))
        {
            known.LastUse = uses;
            return known;
        }

        var recording = new CudaRecording(program.CudaSchedule, capture, isLarge);
        var steps = CountOf(recording.Nodes);
        while (programs.Count > 0 && programs.Values.Sum(p => p.Steps) + steps > MostSteps)
        {
            var (key, oldest) = programs.MinBy(p => p.Value.LastUse);
            programs.Remove(key);
            Disconnect(oldest);
            Check(Driver.Free(oldest.Script));
            if (ReferenceEquals(key.Program, program) || programs.Keys.Any(k => ReferenceEquals(k.Program, key.Program))) continue;

            // Nothing of that program is left, so its kernels go too, and what was learned of it.
            learned.Remove(key.Program);
            if (!kernels.Remove(key.Program, out var gone)) continue;
            foreach (var module in gone.Modules) Check(Driver.ModuleUnload(module));
        }

        if (!kernels.ContainsKey(program)) kernels.Add(program, Translate([.. program.Cuda]));
        ulong script;
        Check(Driver.Allocate(&script, (nuint)recording.Script.Length * 4));
        Write<uint>(script, recording.Script);
        return programs[(program, capture, isLarge)] = new(recording, steps, script) { LastUse = uses };

        static int CountOf(IReadOnlyList<CudaNode> nodes) => nodes.Sum(n => n is CudaLoop loop ? 1 + CountOf(loop.Body) : 1);
    }

    /// <summary>Makes the graph of a program. Each step has as many blocks as the card runs at a time, however much there is to do.</summary>
    void Connect(Prepared prepared, ParallelProgram program)
    {
        var memory = (state.Address, counters.Address, status.Address);
        if (prepared.Run != 0 && prepared.Memory == memory) return;
        Disconnect(prepared);
        nint made, run;
        Check(Driver.GraphCreate(&made, 0));
        var graph = prepared.Graph = made;
        var values = stackalloc ulong[6];
        var parameters = stackalloc void*[7];
        var given = stackalloc uint[PtxWriter.NumbersGiven];
        for (var i = 0; i < 6; i++) parameters[i] = &values[i];
        parameters[6] = given;
        var (script, own) = (prepared.Recording.Script, kernels[program].Kernels);
        var nobody = program.CudaSchedule.Rules.Count;
        const uint Notes = 1u << 31;
        Add(graph, prepared.Recording.Nodes, 0);
        Check(Driver.GraphInstantiate(&run, graph, 0));
        (prepared.Run, prepared.Memory) = (run, memory);

        void Add(nint into, IReadOnlyList<CudaNode> nodes, ulong handle)
        {
            nint before = 0, node;
            int? rule = null;
            ulong condition = 0;
            for (var n = 0; n < nodes.Count; n++)
            {
                var one = nodes[n];
                if (one is CudaLoop loop)
                {
                    // The condition begins as true, and the last step of each round decides it.
                    if (!loop.IsDecidedBefore) Check(Driver.GraphCreateHandle(&condition, graph, context, 1, 1));
                    var what = new Driver.LoopNode { Kind = Driver.Conditional, Handle = condition, Condition = loop.IsOnce ? Driver.If : Driver.While, Bodies = 1, Context = context };
                    Check(Driver.GraphAddLoop(&node, into, &before, before == 0 ? 0u : 1, &what));
                    Add(what.Made[0], loop.Body, condition);
                    (before, rule) = (node, null);
                    continue;
                }

                var step = (CudaStep)one;
                var decides = n + 1 < nodes.Count && nodes[n + 1] is CudaLoop { IsDecidedBefore: true };
                if (decides) Check(Driver.GraphCreateHandle(&condition, graph, context, 1, 1));
                var (function, threads) = step.Command is { } command ? commands[command] : own[step.Kernel];
                (values[0], values[1], values[2]) = (state.Address, prepared.Script + (ulong)step.Script * 4, status.Address);
                (values[3], values[4], values[5]) = (counters.Address + (ulong)step.Counter * 4, decides ? condition : handle, (uint)(step.Rule < 0 ? nobody : step.Rule) | (rule == step.Rule && !ReferenceEquals(one, nodes[^1]) ? 0 : Notes));
                rule = step.Rule;
                for (var i = 0; i < PtxWriter.NumbersGiven; i++) given[i] = step.Script + i < script.Length ? script[step.Script + i] : 0;
                var kernel = new Driver.KernelNode
                {
                    Function = function, ThreadsX = (uint)threads, ThreadsY = 1, ThreadsZ = 1,
                    BlocksX = step.IsAlone ? 1 : (uint)(processors * Math.Min(BlocksEach, ThreadsEach / threads)), BlocksY = 1, BlocksZ = 1, Parameters = parameters,
                };
                Check(Driver.GraphAddKernel(&node, into, &before, before == 0 ? 0u : 1, &kernel));
                before = node;
            }
        }
    }

    static void Disconnect(Prepared prepared)
    {
        if (prepared.Run != 0) Check(Driver.GraphRunDestroy(prepared.Run));
        if (prepared.Graph != 0) Check(Driver.GraphDestroy(prepared.Graph));
        (prepared.Run, prepared.Graph) = (0, 0);
    }

    static ulong Aligned(ulong size) => (size + CudaState.Alignment - 1) / CudaState.Alignment * CudaState.Alignment;

    /// <param name="longest">For how many nanoseconds a kernel goes on that works until nothing is left.</param>
    public DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options, ulong longest)
    {
        Check(Driver.ContextSetCurrent(context));
        var schedule = program.CudaSchedule;

        // Where the inputs will be: one after another from the start of the heap.
        var placed = new List<(int Column, Array Values, ulong Start, ulong Size)>();
        var (used, position) = (0UL, 0);
        var rows = new int[schedule.Inputs.Count];
        for (var t = 0; t < rows.Length; t++)
        {
            var table = schedule.Inputs[t];
            var isBytes = schedule.Columns[table.Columns[0]] == 'b';
            rows[t] = isBytes ? input.Bytes?.Length ?? 0 : input.Tables[position].Rows;
            if (isBytes)
            {
                var size = (ulong)schedule.BytesWithTexts(rows[t]);
                if (size > 0) placed.Add((table.Columns[0], input.Bytes ?? [], used, size));
                used += Aligned(size);
                continue;
            }

            for (var i = 0; i < table.Columns.Length && rows[t] > 0; i++)
            {
                var size = (ulong)rows[t] * (ulong)CudaRecording.SizeOf(schedule.Columns[table.Columns[i]]);
                placed.Add((table.Columns[i], input.Tables[position][i], used, size));
                used += Aligned(size);
            }

            position++;
        }

        var allowed = Math.Min((ulong)(options.Memory ?? UsualRoom), mostRoom);
        var room = Math.Min(allowed, Math.Max((ulong)LeastRoom, (ulong)(used * learned.GetValueOrDefault(program, FirstGuess))));
        if (used > room) return new(RunStatus.NeedsMoreRoom, $"The input alone needs {used} bytes.", (long)used, []);
        var prepared = Prepare(program, options.Capture, rows.DefaultIfEmpty(0).Max() >> CudaHashing.LeastRows > 0);
        var recording = prepared.Recording;

        // A sort has the most tiles: 256 statuses for each of its own, of rows that have at least three columns of 4 bytes.
        var tiles = room / 12 / CudaSorting.RowsInBlock * 256 + 4096;
        Reserve(heap, room);
        Reserve(state, (ulong)recording.StateSize * 8);
        Reserve(counters, (ulong)recording.Counters * 4 + 4);
        if (Reserve(status, tiles * 8) || epoch > CudaState.MostEpochs / 2)
        {
            Check(Driver.Clear(status.Address, 0, (nuint)status.Size));
            epoch = 1;
        }

        Connect(prepared, program);
        var initial = new ulong[recording.StateSize];
        (initial[CudaState.Used], initial[CudaState.Most], initial[CudaState.Room]) = (used, used, room);
        (initial[CudaState.Placed], initial[CudaState.Places], initial[CudaState.Heap]) = ((ulong)placed.Count, (ulong)recording.PlacesStart, heap.Address);
        (initial[CudaState.LastRule], initial[CudaState.Times]) = ((ulong)schedule.Rules.Count, (ulong)recording.TimesStart);
        (initial[CudaState.Epoch], initial[CudaState.Tiles]) = (epoch, status.Size / 8);
        initial[CudaRecording.Rows(Schedule.One)] = 1;
        initial[recording.Allowed] = allowed;
        initial[recording.Blocks] = (ulong)(processors * ThreadsEach / 256);
        initial[recording.Longest] = longest;
        for (var t = 0; t < rows.Length; t++) initial[CudaRecording.Rows(schedule.Inputs[t].Rows)] = (ulong)rows[t];
        for (var i = 0; i < placed.Count; i++)
        {
            var (column, values, start, size) = placed[i];
            var slot = recording.Slot(column);
            (initial[slot], initial[slot + 1], initial[recording.PlacesStart + i]) = (heap.Address + start, size, (ulong)slot);
            if (values is not byte[] bytes || schedule.Columns[column] != 'b')
            {
                Copy(values, start, size);
                continue;
            }

            Copy(bytes, start, (ulong)bytes.Length);
            Copy(schedule.Texts, start + (ulong)Schedule.TextsAfter(bytes.Length), (ulong)schedule.Texts.Length);
        }

        void Copy(Array values, ulong start, ulong size)
        {
            if (size == 0) return;
            var handle = GCHandle.Alloc(values, GCHandleType.Pinned);
            try
            {
                Check(Driver.CopyToDevice(heap.Address + start, (void*)handle.AddrOfPinnedObject(), (nuint)size));
            }
            finally
            {
                handle.Free();
            }
        }

        Write<ulong>(state.Address, initial);
        Check(Driver.GraphLaunch(prepared.Run, 0));
        var final = Read<ulong>(state.Address, recording.StateSize);
        epoch = (final[CudaState.Epoch] & (CudaState.MostEpochs - 1)) + final[CudaState.Epochs];

        var most = (long)final[CudaState.Most];
        var costs = schedule.Rules.Select((rule, i) => rule.Cost(
            rule.Rows < 0 ? -1 : (long)final[CudaRecording.Rows(rule.Rows)], (int)final[CudaRecording.Rows(rule.Rounds)], TimeSpan.FromMicroseconds(final[recording.TimesStart + i] / 1000.0))).ToList();
        if (final[CudaState.Failure] == CudaState.NoRoom)
        {
            // The next run begins with what this one lacked, and more, because it stopped before it knew everything.
            var needed = final[CudaState.Detail];
            learned[program] = needed * 2.0 / Math.Max(used, 1);

            // Only a guess of the memory was too small, and not what the host allows. The attempt left nothing behind.
            if (room < allowed) return Run(program, input, options, longest);
            return new(RunStatus.NeedsMoreRoom, $"The run needs at least {needed} bytes, and had {room}.", (long)needed, costs);
        }

        if (final[CudaState.Failure] == CudaState.Broken) return new(RunStatus.Defect, recording.Promises[(int)final[CudaState.Detail]], most, costs);
        learned[program] = Math.Max(learned.GetValueOrDefault(program), most * 1.25 / Math.Max(used, 1));
        var written = schedule.Rules.Where(r => r.Bytes >= 0).ToDictionary(r => r.Bytes);
        var columns = recording.Outputs.ToDictionary(o => o.Column, o =>
        {
            var (from, count) = (final[o.Slot], (int)final[o.Rows]);
            return written.ContainsKey(o.Column) ? Read<byte>(from, count) : schedule.Columns[o.Column] == 'w' ? Read<long>(from, count) : (Array)Read<int>(from, count);
        });
        return new(RunStatus.Done, null, most, costs)
        {
            Computation = TimeSpan.FromMicroseconds((final[CudaState.Last] - final[CudaState.First]) / 1000.0),
            Facts = [.. schedule.Facts.Select(f => f.IsOutput || options.Capture ? f.Columns.Select(c => columns[c]).ToArray() : null)],
            Unknown = [.. schedule.Facts.Select(f => f.UnknownRows != 0 && (f.IsOutput || options.Capture) ? f.Unknown.Select(c => columns[c]).ToArray() : null)],
            Written = written.Values.ToDictionary(r => r.Name, r => (byte[])columns[r.Bytes]),
        };
    }

    /// <summary>
    /// Gives everything back one by one, because the driver keeps what a context still has when it is destroyed. If the card
    /// is gone, none of that works, and nothing more can be done.
    /// </summary>
    public void Dispose()
    {
        Driver.ContextSetCurrent(context);
        foreach (var prepared in programs.Values)
        {
            Driver.GraphRunDestroy(prepared.Run);
            Driver.GraphDestroy(prepared.Graph);
            Driver.Free(prepared.Script);
        }

        foreach (var module in kernels.Values.SelectMany(p => p.Modules).Concat(own)) Driver.ModuleUnload(module);
        foreach (var memory in (Memory[])[heap, state, counters, status]) Driver.Free(memory.Address);
        Driver.ContextDestroy(context);
    }
}
