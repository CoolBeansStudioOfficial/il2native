using System.Diagnostics;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using Canopy.Parallel;

namespace Canopy.Cuda;

/// <summary>What Canopy keeps on a card from one run to the next: kernels, graphs and memory. Nothing about what a program needs is kept: that comes from the input and the options.</summary>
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
    /// <param name="nodes">Where the card has the list of kernels that may be left out: for each what kernels call it, the most blocks and how many it has now.</param>
    sealed class Prepared(CudaRecording recording, int steps, ulong script, ulong nodes)
    {
        public const int NumbersOfNode = 3;

        public ulong Nodes => nodes;

        public CudaRecording Recording => recording;

        public int Steps => steps;

        public ulong Script => script;

        public nint Graph, Run;

        /// <summary>What the graph was made for: where the state, the counters and the status are, and how large the status is, which chains have parts of.</summary>
        public (ulong State, ulong Counters, ulong Status, ulong StatusSize) Memory;
        public long LastUse;
    }

    readonly nint context;
    readonly int processors;
    readonly int mostShared;

    /// <summary>For kernels with large blocks, how much shared memory they run with, in percent.</summary>
    readonly Dictionary<nint, ulong> sharedParts = [];
    readonly ulong mostRoom;
    readonly bool leavesOut;
    readonly Dictionary<string, (nint Function, int Threads)> commands = [];
    readonly Dictionary<ParallelProgram, (IReadOnlyList<(nint, int)> Kernels, IReadOnlyList<nint> Modules)> kernels = [];
    readonly Dictionary<(ParallelProgram Program, bool Capture, bool IsLarge, bool IsAmple, bool IsFar, bool Carries, CudaBounds Bounds), Prepared> programs = [];

    readonly IReadOnlyList<nint> own;
    readonly CudaChecks? checks;
    readonly Memory heap = new(), state = new(), counters = new(), status = new();
    ulong epoch;
    long uses;

    /// <summary>The host's memory for outputs.</summary>
    void* published;
    ulong publishedSize;

    /// <summary>The fewest bytes that a run gets after one without room, if the host allows them.</summary>
    const ulong AfterLack = 1 << 26;

    /// <summary>How much of it a run has that lacked memory the last time and of whose answer nothing is known.</summary>
    const ulong MostReadAtOnce = 1 << 28;


    /// <summary>Where translated kernels are kept, and what they were translated for.</summary>
    readonly string? folder;
    readonly string card = "";

    /// <summary>The bytes that the last attempt asked the card for, and how many attempts were given to it.</summary>
    public ulong Asked { get; private set; }


    /// <summary>How often the last run gave work to the card, and how often it waited for the card.</summary>
    public int Submissions { get; private set; }

    public int Waits { get; private set; }

    /// <summary>For tests: the sum of what the last run noted as times of rules.</summary>
    public ulong Noted { get; private set; }

    /// <summary>For tests: what the card has, as if it had no more.</summary>
    public ulong MostBytes { get; set; } = ulong.MaxValue;

    /// <summary>What the heap is filled with before a run.</summary>
    public HeapLeft Left { get; set; }

    /// <summary>How long the last run had kernels translated and graphs made.</summary>
    public TimeSpan Preparing { get; set; }

    /// <summary>Has a program's kernels translated, if they are not.</summary>
    public void Translated(ParallelProgram program)
    {
        Check(Driver.ContextSetCurrent(context));
        if (!kernels.ContainsKey(program)) kernels.Add(program, Translate([.. program.Cuda]));
    }

    public CudaSession(int device, bool isChecked, string? cache)
    {
        folder = cache;
        const uint WaitsByLooking = 1;
        fixed (nint* made = &context) Check(Driver.ContextCreate(made, WaitsByLooking, device));
        if (isChecked) checks = new();
        int count;
        nuint memory;
        Check(Driver.DeviceGetAttribute(&count, Driver.SmCount, device));
        Check(Driver.DeviceTotalMemory(&memory, device));
        int shared;
        Check(Driver.DeviceGetAttribute(&shared, Driver.MostShared, device));
        (processors, mostRoom, mostShared) = (count, memory, shared);
        int version;
        Check(Driver.GetVersion(&version));
        leavesOut = version >= Driver.LeavesOut;
        var called = stackalloc byte[256];
        int major, driver;
        const int Major = 75;
        Check(Driver.DeviceGetName(called, 256, device));
        Check(Driver.DeviceGetAttribute(&major, Major, device));
        Check(Driver.GetVersion(&driver));
        card = $"{Marshal.PtrToStringUTF8((nint)called)} {major} {driver}\n";
        var all = CudaBuilt.Sources(leavesOut);
        (var translated, own) = Translate(CudaBuilt.Read(leavesOut));
        foreach (var (text, kernel) in all.Zip(translated)) commands.Add(text, kernel);
    }

    internal static void Check(int result, [CallerArgumentExpression(nameof(result))] string call = "")
    {
        if (result == Driver.NoMemory) throw new DeviceLostException(DeviceLostException.NoMemory);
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

        if (checks is not null) texts = checks.Added(texts);
        var (made, modules) = (new (nint, int)[texts.Count], new List<nint>());
        var joined = parts.Select(p => PtxWriter.Join([.. p.Select(i => texts[i])], checks is null ? "" : CudaChecks.Beginning)).ToList();
        foreach (var ((image, (_, kernels)), numbers) in Linked([.. joined.Select(j => j.Module)]).Zip(joined).Zip(parts))
        {
            nint module;
            fixed (byte* data = image) Check(Driver.ModuleLoad(&module, data, 0, null, null));
            modules.Add(module);
            foreach (var ((called, threads), number) in kernels.Zip(numbers))
            {
                nint function;
                fixed (byte* name = Encoding.ASCII.GetBytes(called + "\0")) Check(Driver.ModuleGetFunction(&function, module, name));
                MakeRoomFor(function, threads);
                made[number] = (function, threads);
            }
        }

        return (made, modules);
    }

    /// <summary>
    /// Finds how much shared memory a kernel needs so that a processor of the card can have as many blocks of it at a time as its registers let it. The driver
    /// gives one with large blocks less than that: one block at a time and not two of a sort whose keys have more than 32 bits.
    /// </summary>
    void MakeRoomFor(nint function, int threads)
    {
        const int Registers = 1 << 16, LeastShared = 1 << 14;
        int shared, registers;

        // A kernel that is gone may have had the same handle.
        sharedParts.Remove(function);
        Check(Driver.FunctionGetAttribute(&shared, Driver.SharedBytesTaken, function));
        Check(Driver.FunctionGetAttribute(&registers, Driver.RegistersTaken, function));
        if (shared == 0 || mostShared == 0) return;
        var blocks = Math.Min(Math.Min(BlocksEach, ThreadsEach / threads), Math.Min(Registers / (threads * Math.Max(registers, 1)), mostShared / shared));
        if (blocks > 0 && blocks * shared > LeastShared) sharedParts[function] = (ulong)Math.Min(100, (100L * blocks * shared + mostShared - 1) / mostShared);
    }

    readonly Simultaneous translating = new();

    /// <summary>For tests: how many modules were translated at the same time, at the most.</summary>
    public int MostTranslatedAtOnce => translating.Most;

    IReadOnlyList<byte[]> Linked(IReadOnlyList<string> modules)
    {
        try
        {
            return [.. Partitioner.Create(modules, EnumerablePartitionerOptions.NoBuffering).AsParallel().AsOrdered().Select(m => translating.Do(() => Link(m)))];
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
        var kept = folder is null ? null : Path.Combine(folder, KernelFiles.NameOf(Encoding.UTF8.GetBytes(card + code)));
        if (kept is not null && KernelFiles.Read(kept) is { } known) return known;
        const int ErrorLog = 5, ErrorLogSize = 6, Room = 8192, Text = 1;
        var names = stackalloc int[2] { ErrorLog, ErrorLogSize };
        var log = stackalloc byte[Room];
        var values = stackalloc void*[2] { log, (void*)Room };
        nint link, before;
        byte* image;
        nuint length;
        log[0] = 0;
        Check(Driver.ContextGetCurrent(&before));
        if (before != context) Check(Driver.ContextSetCurrent(context));
        try
        {
            Check(Driver.LinkCreate(2, names, values, &link));
            try
            {
                var text = Encoding.ASCII.GetBytes(code + "\0");
                fixed (byte* data = text)
                    if (Driver.LinkAdd(link, Text, data, (nuint)text.Length, null, 0, null, null) != 0 || Driver.LinkComplete(link, &image, &length) != 0)
                        throw new InvalidOperationException($"A kernel was rejected. {Marshal.PtrToStringUTF8((nint)log)}");
                var made = new ReadOnlySpan<byte>(image, (int)length).ToArray();
                if (kept is not null) KernelFiles.Write(kept, made);
                return made;
            }
            finally
            {
                _ = Driver.LinkDestroy(link);
            }
        }
        finally
        {
            // A thread of the pool is left without one. What it had may be gone by now, and giving that back would end the process.
            if (before != context) _ = Driver.ContextSetCurrent(0);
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

    /// <summary>A run without room. If it needs more than the card has, it says so, and that another run would end the same way.</summary>
    DeviceResult NoRoom(string what, ulong needed, IReadOnlyList<RuleCost> costs, bool isBeyond = false)
    {
        isBeyond |= needed > mostRoom;
        var advice = isBeyond ? " This device cannot hold the run, and another run on it would not either." : "";
        return new(RunStatus.NeedsMoreRoom, what + advice, (long)needed, costs) { IsBeyondDevice = isBeyond };
    }

    /// <summary>Memory of the host that kernels can write, and that the host reads at once.</summary>
    void ReserveOnHost(ulong bytes)
    {
        const ulong LittleRoom = 1 << 24;
        const uint ReachableByAll = 1, OnTheCard = 2;
        bytes = Aligned(Math.Max(bytes, 8));
        if (publishedSize >= bytes && (publishedSize / 4 <= bytes || publishedSize <= LittleRoom)) return;
        if (published != null) Check(Driver.FreeOnHost(published));
        published = null;
        publishedSize = 0;
        void* made;
        Check(Driver.AllocateOnHost(&made, (nuint)bytes, ReachableByAll | OnTheCard));
        published = made;
        publishedSize = bytes;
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
    /// <param name="isAmple">Whether all counted results have room for as many rows as they could have.</param>
    /// <param name="isFar">Whether there may be so many rows that places in any order are written by regions.</param>
    /// <param name="carries">Whether there may be so many that the next bits of long keys move along with them.</param>
    Prepared Prepare(ParallelProgram program, bool capture, bool isLarge, bool isAmple, bool isFar, bool carries, CudaBounds bounds)
    {
        uses++;
        if (programs.TryGetValue((program, capture, isLarge, isAmple, isFar, carries, bounds), out var known))
        {
            known.LastUse = uses;
            return known;
        }

        var started = Stopwatch.GetTimestamp();
        var recording = new CudaRecording(program.CudaSchedule, capture, isLarge, isAmple, isFar, carries, bounds);
        var steps = CountOf(recording.Nodes);
        while (programs.Count > 0 && programs.Values.Sum(p => p.Steps) + steps > MostSteps)
        {
            var (key, oldest) = programs.MinBy(p => p.Value.LastUse);
            programs.Remove(key);
            Disconnect(oldest);
            Check(Driver.Free(oldest.Script));
            Check(Driver.Free(oldest.Nodes));
            if (ReferenceEquals(key.Program, program) || programs.Keys.Any(k => ReferenceEquals(k.Program, key.Program))) continue;

            // Nothing of that program is left, so its kernels go too.
            if (!kernels.Remove(key.Program, out var gone)) continue;
            foreach (var module in gone.Modules) Check(Driver.ModuleUnload(module));
        }

        if (!kernels.ContainsKey(program)) kernels.Add(program, Translate([.. program.Cuda]));
        ulong script, nodes;
        Check(Driver.Allocate(&script, (nuint)recording.Script.Length * 4));
        Write<uint>(script, recording.Script);
        Check(Driver.Allocate(&nodes, (nuint)(recording.NodesLeftOut + 1) * Prepared.NumbersOfNode * 8));
        Preparing += Stopwatch.GetElapsedTime(started);
        return programs[(program, capture, isLarge, isAmple, isFar, carries, bounds)] = new(recording, steps, script, nodes) { LastUse = uses };

        static int CountOf(IReadOnlyList<CudaNode> nodes) => nodes.Sum(n => n is CudaLoop loop ? 1 + CountOf(loop.Body) : 1);
    }

    /// <summary>How many chains with tiles may run beside one that sorts, and how many times as many statuses that one has.</summary>
    public const int ChainsAside = 4, MoreInFirst = 8;

    /// <summary>
    /// How many statuses there are for so much room. A sort has the most tiles: 256 statuses for each of its own, of rows that have at least three
    /// columns of 4 bytes. Those of others have at least 256 rows, with one such column.
    /// </summary>
    static ulong TilesFor(ulong room) =>
        Math.Max((room / 12 / CudaSorting.RowsInBlock * 256 + 4096 + MoreInFirst - 1) / MoreInFirst, room / 4 / 256 + 4096) * (MoreInFirst + ChainsAside);

    /// <summary>
    /// Makes the graph of a program. The steps between two preparations are in chains that need nothing from each other. If the driver lets
    /// preparations say so, they are launched with as many blocks as their rows need. Otherwise each has as many as the card runs at a time.
    /// </summary>
    void Connect(Prepared prepared, ParallelProgram program)
    {
        var memory = (state.Address, counters.Address, status.Address, status.Size);
        if (prepared.Run != 0 && prepared.Memory == memory) return;
        Disconnect(prepared);
        nint made, run;
        Check(Driver.GraphCreate(&made, 0));
        var graph = prepared.Graph = made;
        var values = stackalloc ulong[6];
        var parameters = stackalloc void*[7];
        var given = stackalloc uint[PtxWriter.NumbersGiven];
        var updatable = stackalloc ulong[8];
        for (var i = 0; i < 6; i++) parameters[i] = &values[i];
        parameters[6] = given;
        var (script, own) = (prepared.Recording.Script, kernels[program].Kernels);
        var nobody = program.CudaSchedule.Rules.Count;
        var prepare = commands[CudaPreparing.For(prepared.Recording.MostPlaces, leavesOut)];
        var leftOut = new ulong[prepared.Recording.NodesLeftOut * Prepared.NumbersOfNode];
        Add(graph, prepared.Recording.Nodes, 0);
        Check(Driver.GraphInstantiate(&run, graph, 0));
        (prepared.Run, prepared.Memory) = (run, memory);
        if (!leavesOut || leftOut.Length == 0) return;
        Write<ulong>(prepared.Nodes, leftOut);
        Check(Driver.GraphUpload(run, 0));

        void Add(nint into, IReadOnlyList<CudaNode> nodes, ulong handle)
        {
            // What came before all chains, and the last kernel of each chain.
            nint[] before = [];
            var ends = new SortedDictionary<int, nint>();
            ulong condition = 0;
            for (var n = 0; n < nodes.Count; n++)
            {
                var one = nodes[n];
                var step = one as CudaStep;
                nint[] after = step is { Chain: >= 0 } ? ends.TryGetValue(step.Chain, out var last) ? [last] : before : ends.Count > 0 ? [.. ends.Values] : before;
                nint node;
                if (one is CudaLoop loop)
                {
                    // The condition begins as true, and the last step of each round decides it.
                    if (!loop.IsDecidedBefore) Check(Driver.GraphCreateHandle(&condition, graph, context, 1, 1));
                    var what = new Driver.LoopNode { Kind = Driver.Conditional, Handle = condition, Condition = loop.IsOnce ? Driver.If : Driver.While, Bodies = 1, Context = context };
                    fixed (nint* waits = after) Check(Driver.GraphAddLoop(&node, into, waits, (nuint)after.Length, &what));
                    Add(what.Made[0], loop.Body, condition);
                }
                else
                {
                    var decides = n + 1 < nodes.Count && nodes[n + 1] is CudaLoop { IsDecidedBefore: true };
                    if (decides) Check(Driver.GraphCreateHandle(&condition, graph, context, 1, 1));
                    var (function, threads) = step!.Kernel >= 0 ? own[step.Kernel] : step.Command is { } command ? commands[command] : prepare;

                    // The first chain has most of the statuses, and each of the others with tiles some behind those.
                    var tiles = step.Chain is > 0 and <= ChainsAside ? status.Size / 8 / (MoreInFirst + ChainsAside) * (ulong)(MoreInFirst + step.Chain - 1) : 0;
                    (values[0], values[1], values[2]) = (state.Address, prepared.Script + (ulong)step.Script * 4, status.Address + tiles * 8);
                    (values[3], values[4], values[5]) = (counters.Address + (ulong)step.Counter * 4, decides ? condition : handle, (uint)(step.Rule < 0 ? nobody : step.Rule));
                    for (var i = 0; i < PtxWriter.NumbersGiven; i++) given[i] = step.Script + i < script.Length ? script[step.Script + i] : 0;
                    var kernel = new Driver.KernelNode
                    {
                        Function = function, ThreadsX = (uint)threads, ThreadsY = 1, ThreadsZ = 1,
                        BlocksX = step.IsAlone ? 1 : (uint)(processors * Math.Min(BlocksEach, ThreadsEach / threads)), BlocksY = 1, BlocksZ = 1, Parameters = parameters,
                    };
                    fixed (nint* waits = after) Check(Driver.GraphAddKernel(&node, into, waits, (nuint)after.Length, &kernel));
                    if (sharedParts.TryGetValue(function, out var part))
                    {
                        // It is a hint. A driver that does not know it goes on as before.
                        for (var i = 0; i < 8; i++) updatable[i] = i == 0 ? part : 0;
                        _ = Driver.GraphSetAttribute(node, Driver.SharedPart, updatable);
                    }

                    if (leavesOut && step.Node >= 0)
                    {
                        for (var i = 0; i < 8; i++) updatable[i] = i == 0 ? 1u : 0;
                        Check(Driver.GraphSetAttribute(node, Driver.Updatable, updatable));
                        (leftOut[Prepared.NumbersOfNode * step.Node], leftOut[Prepared.NumbersOfNode * step.Node + 1], leftOut[Prepared.NumbersOfNode * step.Node + 2]) = (updatable[1], kernel.BlocksX, kernel.BlocksX);
                    }
                }

                if (step is { Chain: >= 0 })
                {
                    ends[step.Chain] = node;
                    continue;
                }

                before = [node];
                ends.Clear();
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

    /// <param name="bounds">From how many rows on it goes which way.</param>
    public DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options, CudaBounds bounds, Action? launched)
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

        (Submissions, Waits) = (0, 0);
        var allowed = Math.Min((ulong)(options.Memory ?? UsualRoom), mostRoom);
        // Nobody knows what lies beyond the first table that had no place. So after a run that lacked memory comes one with twice what
        // that one had, and twice what it knew to be needed. That is not all the host allows: others may want the card's memory.
        var tried = options.Tried;
        var room = Math.Min(allowed, tried.Lacks > 0
            ? Math.Max(AfterLack, 2 * (ulong)Math.Max(tried.Had, tried.Needed))
            : options.StartingMemory is { } known ? Math.Max((ulong)LeastRoom, Math.Max(used, (ulong)known + (ulong)known / 4))
            : Math.Max((ulong)LeastRoom, (ulong)(used * FirstGuess)));
        if (tried.IsSearching)
        {
            if (tried.MostToAsk((long)used) is not { } asking)
                return NoRoom($"The card refused {tried.Refused} bytes, and a run of {tried.Had} had too few.", Math.Max((ulong)tried.Needed, used), [], isBeyond: true);
            room = Math.Min(room, (ulong)asking);
        }

        if (used > room) return NoRoom($"The input alone needs {used} bytes.", used, []);

        // Whether all that rows are counted for could have a result for each row, and as much is still free for everything else.
        bool IsAmple()
        {
            var most = (ulong)rows.DefaultIfEmpty(0).Max();
            var wanted = 0UL;
            foreach (var fold in schedule.Commands.OfType<Fold>())
            {
                var over = Enumerable.Range(0, rows.Length).FirstOrDefault(t => schedule.Inputs[t].Rows == fold.Rows, -1);
                wanted += (over < 0 ? most : (ulong)rows[over]) * (ulong)fold.Results.Where(r => r.Counted >= 0).Sum(r => r.Scale * r.Columns.Sum(c => CudaRecording.SizeOf(schedule.Columns[c])));
            }

            return wanted < room / (ulong)bounds.AmpleTimes && used + (ulong)bounds.AmpleTimes * wanted <= room;
        }

        var largest = options.InputSize ?? rows.DefaultIfEmpty(0).Max();
        var prepared = Prepare(program, options.Capture, largest >= bounds.HashRows, IsAmple(), largest > bounds.FarRows, largest > bounds.CarryRows, bounds);
        var recording = prepared.Recording;

        var tiles = TilesFor(room);
        Asked = room;
        if (room > MostBytes) throw new DeviceLostException(DeviceLostException.NoMemory);
        Reserve(heap, room);
        Reserve(state, (ulong)(recording.PlacesStart + CudaPreparing.NumbersOfPlace * Math.Max(recording.MostPlaces + 1, CudaPreparing.PlacesAtOnce)) * 8);
        Reserve(counters, (ulong)recording.Counters * 4 + 4);
        if (Reserve(status, tiles * 8) || epoch > CudaState.MostEpochs / 2)
        {
            Check(Driver.Clear(status.Address, 0, (nuint)status.Size));
            epoch = 1;
        }

        // The outputs are all in the heap at the end, and take no more room in the host's memory than they do there, so as much as
        // the tables have is always enough. That memory cannot be moved, and so keeps much from everyone: once a run has shown how
        // large answers are, it is less, and after a run that lacked memory, no more than so much.
        var expected = (ulong)tried.Answer;
        var kept = expected > 0 ? Math.Max(2 * expected, LeastRoom) : tried.Lacks > 0 ? MostReadAtOnce : room;
        ReserveOnHost(Math.Min(room, kept));
        Connect(prepared, program);

        // What a kernel reads that nobody wrote is often right by chance. So checked runs begin with something else each time.
        if (checks is not null) Check(Driver.Clear(heap.Address, checks.NextRest(), (nuint)heap.Size));
        if (Left != HeapLeft.AsItIs)
        {
            var words = HeapFill.Of(Left);
            fixed (uint* from = words)
                for (var done = 0UL; done < (ulong)heap.Size; done += HeapFill.Words * 4)
                    Check(Driver.CopyToDevice(heap.Address + done, from, (nuint)Math.Min(HeapFill.Words * 4UL, (ulong)heap.Size - done)));
        }
        var (initial, places) = (new ulong[recording.PlacesStart], new ulong[placed.Count * CudaPreparing.NumbersOfPlace]);
        initial[recording.NodesAt] = prepared.Nodes;
        (initial[CudaState.Used], initial[CudaState.Most], initial[CudaState.Room]) = (used, used, room);
        (initial[CudaState.Placed], initial[CudaState.Heap], initial[CudaState.LastRule]) = ((ulong)placed.Count, heap.Address, (ulong)schedule.Rules.Count);
        (initial[CudaState.Epoch], initial[CudaState.Tiles]) = (epoch, status.Size / 8);
        initial[CudaState.Timed] = options.TimeRules ? 1UL : 0;
        initial[CudaRecording.Rows(Schedule.One)] = 1;
        initial[recording.Blocks] = (ulong)(processors * ThreadsEach / 256);
        initial[recording.Longest] = bounds.LongestKernel;
        initial[recording.Allowed] = allowed;
        (initial[recording.PublishTo], initial[recording.PublishRoom]) = ((ulong)published, publishedSize / 8);
        for (var t = 0; t < rows.Length; t++) initial[CudaRecording.Rows(schedule.Inputs[t].Rows)] = (ulong)rows[t];
        for (var i = 0; i < placed.Count; i++)
        {
            var (column, values, start, size) = placed[i];
            var slot = recording.Slot(column);
            (initial[slot], initial[slot + 1]) = (heap.Address + start, size);
            (places[i * CudaPreparing.NumbersOfPlace], places[i * CudaPreparing.NumbersOfPlace + 1], places[i * CudaPreparing.NumbersOfPlace + 2]) = ((ulong)slot, heap.Address + start, size);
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

        if (checks is not null)
        {
            initial[CudaState.Regions] = checks.Allow(
            [
                (heap.Address, heap.Size), (state.Address, state.Size), (counters.Address, counters.Size), (status.Address, status.Size),
                (prepared.Script, (ulong)recording.Script.Length * 4), (prepared.Nodes, (ulong)(recording.NodesLeftOut + 1) * Prepared.NumbersOfNode * 8),
                ((ulong)published, publishedSize),
            ]);
        }

        Write<ulong>(state.Address, initial);
        Write<ulong>(state.Address + (ulong)initial.Length * 8, places);
        ulong[] final;
        try
        {
            Check(Driver.GraphLaunch(prepared.Run, 0));
            Submissions++;
            launched?.Invoke();
            Waits++;
            final = Read<ulong>(state.Address, initial.Length);
        }
        catch (DeviceLostException) when (checks?.Problem is not null)
        {
            final = [];
        }

        if (checks?.Problem is { } problem) throw new DeviceLostException(problem);
        epoch = (final[CudaState.Epoch] & (CudaState.MostEpochs - 1)) + final[CudaState.Epochs];

        Noted = 0;
        for (var i = 0; i <= schedule.Rules.Count; i++) Noted += final[recording.TimesStart + i];
        var most = (long)final[CudaState.Most];
        var costs = schedule.Rules.Select((rule, i) => rule.Cost(
            rule.Rows < 0 ? -1 : (long)final[CudaRecording.Rows(rule.Rows)], (int)final[CudaRecording.Rows(rule.Rounds)], options.TimeRules ? TimeSpan.FromMicroseconds(final[recording.TimesStart + i] / 1000.0) : default)).ToList();
        // A run that stopped short took time too.
        var computation = final[CudaState.Last] > final[CudaState.First] ? TimeSpan.FromMicroseconds((final[CudaState.Last] - final[CudaState.First]) / 1000.0) : default;
        if (final[CudaState.Failure] == CudaState.NoRoom)
        {
            // What is needed is known up to the table that had no place. What comes after it, nobody has counted.
            var needed = final[CudaState.Detail];
            return NoRoom($"The run needs at least {needed} bytes, and had {room}.", needed, costs) with
            {
                Computation = computation,
                Next = room < Math.Min((ulong)(options.Memory ?? UsualRoom), mostRoom) && needed <= mostRoom ? options with { Tried = options.Tried.Lacking((long)room, (long)needed) } : null,
            };
        }

        if (final[CudaState.Failure] == CudaState.Broken) return new(RunStatus.Defect, recording.Promises[(int)final[CudaState.Detail]], most, costs) { Computation = computation };

        var written = schedule.Rules.Where(r => r.Bytes >= 0).ToDictionary(r => r.Bytes);
        var total = 0UL;
        foreach (var o in recording.Outputs) total += (final[o.Rows] * (ulong)CudaRecording.SizeOf(schedule.Columns[o.Column]) + 7) / 8 * 8;
        var next = options with { StartingMemory = most, Tried = new() { Answer = (long)Math.Max(total, 1) } };
        if (total > publishedSize)
            return new(RunStatus.NeedsMoreRoom, $"The answer takes {total} bytes, more than was kept ready to read it back.", (long)Math.Max((ulong)most, total), costs) { Computation = computation, Next = next };
        var at = 0UL;
        var columns = new Dictionary<int, Array>();
        foreach (var o in recording.Outputs)
        {
            var count = (int)final[o.Rows];
            var from = (byte*)published + at;
            columns[o.Column] = written.ContainsKey(o.Column) ? WebGpu.GpuSession.Copied<byte>(from, count)
                : schedule.Columns[o.Column] == 'w' ? WebGpu.GpuSession.Copied<long>(from, count)
                : WebGpu.GpuSession.Copied<int>(from, count);
            at += (final[o.Rows] * (ulong)CudaRecording.SizeOf(schedule.Columns[o.Column]) + 7) / 8 * 8;
        }
        return new(RunStatus.Done, null, most, costs)
        {
            Computation = computation,
            Next = next,
            Facts = [.. schedule.Facts.Select(f => f.IsOutput || options.Capture ? f.Columns.Select(c => columns[c]).ToArray() : null)],
            Unknown = [.. schedule.Facts.Select(f => f.UnknownRows != 0 && (f.IsOutput || options.Capture) ? f.Unknown.Select(c => columns[c]).ToArray() : null)],
            Written = written.Values.ToDictionary(r => r.Name, r => (byte[])columns[r.Bytes]),
        };
    }

    /// <summary>
    /// Gives everything back one by one, because the driver keeps what a context still has when it is destroyed. If the card
    /// is gone, none of that works, and nothing more can be done.
    /// </summary>
    bool isDestroyed;

    /// <summary>Takes everything on the card away at once, as a card that is gone would.</summary>
    public void Destroy()
    {
        Driver.ContextDestroy(context);
        isDestroyed = true;
    }

    public void Dispose()
    {
        // With the card goes all that this had on it, and none of its names means anything any more.
        if (isDestroyed)
        {
            checks?.Dispose();
            return;
        }

        Driver.ContextSetCurrent(context);
        foreach (var prepared in programs.Values)
        {
            Driver.GraphRunDestroy(prepared.Run);
            Driver.GraphDestroy(prepared.Graph);
            Driver.Free(prepared.Script);
            Driver.Free(prepared.Nodes);
        }

        foreach (var module in kernels.Values.SelectMany(p => p.Modules).Concat(own)) Driver.ModuleUnload(module);
        foreach (var memory in (Memory[])[heap, state, counters, status]) Driver.Free(memory.Address);
        if (published != null) Driver.FreeOnHost(published);
        checks?.Dispose();
        Driver.ContextDestroy(context);
    }
}
