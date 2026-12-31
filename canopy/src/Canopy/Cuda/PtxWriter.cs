using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Canopy.Cuda;

/// <summary>
/// Writes a CUDA kernel as PTX, which NVIDIA's driver translates for the card. Functions are written where they are called, so values
/// stay in registers, unless that would make a kernel very long. Only arrays that are too long for registers have memory.
/// </summary>
/// <remarks>
/// Every kernel is launched with the same things: where the run's state, its script, the status of chained tiles and the
/// kernel's own counter are, the handle of the loop it may end, its rule, and the first numbers of its part of the script.
/// </remarks>
sealed class PtxWriter
{
    /// <summary>The most numbers of an array that registers hold. An index that is not known then chooses among all of them.</summary>
    const int InRegisters = 16;

    /// <summary>How many numbers of its part of the script a kernel gets with its launch. Reading those costs nothing.</summary>
    public const int NumbersGiven = 48;

    /// <summary>
    /// What every module begins with. Volta was the first with operations that wait for a whole warp and with an order of
    /// memory that threads can rely on.
    /// </summary>
    public const string Header = ".version 7.0\n.target sm_70\n.address_size 64\n.extern .func cudaGraphSetConditional (.param .b64 handle, .param .b32 value)\n";

    /// <summary>What a module begins with besides if one of its kernels says which others are launched. Drivers before CUDA 12.4 do not have it.</summary>
    const string LeavingOut = $".extern .func (.param .b32 result) {SetEnabled} (.param .b64 node, .param .b32 value)\n.extern .func (.param .b32 result) {SetBlocks} (.param .b64 node, .param .align 4 .b8 value[12])\n";

    const string SetEnabled = "cudaGraphKernelNodeSetEnabled", SetBlocks = "cudaGraphKernelNodeSetGridDim";

    /// <summary>A value: a register or a constant for each number.</summary>
    sealed record Value(CudaType Type, IReadOnlyList<string> Parts)
    {
        public string Only => Parts[0];

        public char Kind => KindOf(Type);
    }

    abstract record Place(CudaType Type)
    {
        public sealed record Registers(CudaType Type, IReadOnlyList<string> Parts) : Place(Type);

        /// <summary>An element of an array in registers.</summary>
        public sealed record Chosen(CudaType Type, IReadOnlyList<string> Parts, string Index) : Place(Type);

        public sealed record Memory(CudaType Type, string Space, string Address, long Offset) : Place(Type);
    }

    /// <param name="caller">Where a function was called whose names these are. What is known there stays so.</param>
    sealed class Scope(Scope? outer, Scope? caller = null)
    {
        readonly Dictionary<string, Place> names = [];
        readonly Dictionary<string, Value> constants = [];

        /// <summary>A constant that was computed on every way that leads here.</summary>
        public Value? Constant(string name) => constants.TryGetValue(name, out var known) ? known : (caller ?? outer)?.Constant(name);

        public void Remember(string name, Value value) => constants.Add(name, value);

        public Place? Find(string name) => names.TryGetValue(name, out var known) ? known : outer?.Find(name);

        public void Add(string name, Place what) => names[name] = what;
    }

    readonly CudaText kernel;
    readonly StringBuilder code = new(), memory = new();
    readonly Scope global = new(null);
    readonly Stack<string> breaks = new(), continues = new();
    int words, truths, longs, labels, arrays;
    (Place? Result, string End) returning;

    /// <summary>The names whose values change in the function being written.</summary>
    HashSet<string> changes = [];

    /// <summary>The registers of variables that change. All others keep what they get, and so need no copy.</summary>
    readonly HashSet<string> changing = [];

    /// <summary>The functions that are called, and not written wherever they are used.</summary>
    readonly CudaCalls called;

    PtxWriter(CudaText kernel, CudaCalls called) => (this.kernel, this.called) = (kernel, called);

    /// <summary>What a kernel begins with, before its number of threads. A module gives each of its kernels another name, and so what those call.</summary>
    const string Threads = "// threads: ", Entry = ".visible .entry kernel(", FarEntry = ".visible .entry far(", RoomyEntry = ".visible .entry roomy(", Function = "function_";

    static readonly CudaText Library = new(CudaLibrary.Text);

    /// <summary>
    /// The constant by which a kernel says how many registers a thread of it may have at most. A driver that links kernels gives them more than one that only
    /// loads them, and with large blocks fewer of these are on a processor of the card at a time then. No other kernel says so: a limit changes how the
    /// driver translates even one that is far below it.
    /// </summary>
    public const string MostRegisters = "MOST_REGISTERS";

    /// <summary>
    /// How many a thread may have in blocks of fewer threads if the first number is not enough there, so that something would be kept in memory: its threads have more rows. The kernel has an entry for each, and
    /// the driver says of the first what it keeps in memory. Which cards need more is nothing that Canopy knows.
    /// </summary>
    public const string MostRegistersFar = "MOST_REGISTERS_FAR";

    /// <summary>
    /// The constant by which a kernel says that its blocks may have only so many threads, with more rows for each, which it sees by <c>threads</c>. A block of fewer threads finds its place
    /// on a processor of the card sooner, but takes longer for its rows. So it is for many rows only. Each size is an entry of its own, in which <c>threads</c> is a constant: what only
    /// the other one does needs no registers there.
    /// </summary>
    public const string FewerThreads = "FEWER_THREADS";

    /// <summary>A number that a kernel says, or null.</summary>
    static string? Said(CudaText kernel, string constant) => kernel.Constants.TryGetValue(constant, out var said) && said is CudaExpr.Literal number ? number.Value.TrimEnd('u') : null;

    string Limit(string entry) => Said(kernel, entry == RoomyEntry ? MostRegistersFar : MostRegisters) is { } most ? $".maxnreg {most}\n" : "";

    /// <summary>Writes a kernel, which may use everything in <see cref="CudaLibrary"/>.</summary>
    public static string Write(string text)
    {
        var kernel = new CudaText(text, Library);
        var called = new CudaCalls(kernel);
        int[] sizes = Said(kernel, FewerThreads) is { } fewer ? [kernel.Threads, int.Parse(fewer, CultureInfo.InvariantCulture)] : [kernel.Threads];
        var functions = string.Concat(called.Apart.Select(f => new PtxWriter(kernel, called).Write(f)));
        List<(string Entry, int Size)> entries = [.. sizes.Select((size, i) => (i == 0 ? Entry : FarEntry, size))];
        if (sizes.Length > 1 && Said(kernel, MostRegistersFar) is not null) entries.Add((RoomyEntry, sizes[1]));
        return $"{Threads}{string.Join(' ', sizes)}\n{functions}{string.Concat(entries.Select(e => new PtxWriter(kernel, called).Write(e.Entry, e.Size)))}";
    }

    /// <summary>
    /// A module of some kernels, with a name for each, and how many threads its blocks have, usually and where rows are many. The last name is of the entry with more registers for many rows, if there is one.
    /// </summary>
    /// <param name="functions">What the kernels call that is not in them.</param>
    public static (string Module, IReadOnlyList<(string Name, string Far, BlockSize Threads, string? Roomy)> Kernels) Join(IReadOnlyList<string> kernels, string functions = "")
    {
        var (module, names) = (new StringBuilder(Header).Append(functions), new List<(string, string, BlockSize, string?)>());
        if (kernels.Any(k => k.Contains(SetEnabled, StringComparison.Ordinal))) module.Append(LeavingOut);
        for (var i = 0; i < kernels.Count; i++)
        {
            var name = $"kernel{i}";
            int[] threads = [.. kernels[i][Threads.Length..kernels[i].IndexOf('\n')].Split(' ').Select(n => int.Parse(n, CultureInfo.InvariantCulture))];
            names.Add((name, threads.Length > 1 ? $"{name}_far" : name, new(threads[0], threads[^1]), kernels[i].Contains(RoomyEntry, StringComparison.Ordinal) ? $"{name}_roomy" : null));
            module.Append(kernels[i].Replace(Entry, $".visible .entry {name}(").Replace(FarEntry, $".visible .entry {name}_far(").Replace(RoomyEntry, $".visible .entry {name}_roomy(").Replace(Function, $"{name}_"));
        }

        return (module.ToString(), names);
    }

    // Registers hold bits, and each instruction says what they mean.

    static char KindOf(CudaType type) => type switch { CudaType.Number number => number.Kind, CudaType.Pointer => 'p', _ => '?' };

    static bool IsWide(char kind) => kind is 'l' or 'm' or 'd' or 'p';

    static bool IsWhole(char kind) => kind is 'i' or 'u' or 'l' or 'm';

    static string Name(char kind) => kind switch
    {
        'i' => "s32", 'u' => "u32", 'l' => "s64", 'm' or 'p' => "u64", 'f' => "f32", 'd' => "f64", 'c' => "s8", 'h' => "u8", 's' => "s16", 't' => "u16",
        _ => throw new NotSupportedException($"A kernel computes with a {kind}."),
    };

    static string Bits(char kind) => IsWide(kind) ? "b64" : "b32";

    /// <summary>The names of the first registers of each kind, which are in most lines.</summary>
    static readonly string[] Words = Numbered("%r"), Truths = Numbered("%p"), Longs = Numbered("%d");

    static string[] Numbered(string prefix) => [.. Enumerable.Range(0, 4096).Select(i => prefix + i.ToString(CultureInfo.InvariantCulture))];

    static string Named(string[] first, string prefix, int number) => number < first.Length ? first[number] : prefix + number.ToString(CultureInfo.InvariantCulture);

    string Word() => Named(Words, "%r", words++);

    string Truth() => Named(Truths, "%p", truths++);

    string Long() => Named(Longs, "%d", longs++);

    string Register(char kind) => kind == 'b' ? Truth() : IsWide(kind) ? Long() : Word();

    string Label() => $"L{labels++}";

    void Line(string line) => code.Append("    ").Append(line).Append(";\n");

    /// <summary>A line that is put together where it stands. It is written without first being made a string of its own.</summary>
    void Line(ref DefaultInterpolatedStringHandler line)
    {
        code.Append("    ").Append(line.Text).Append(";\n");
        line.Clear();
    }

    void At(string label) => code.Append(label).Append(":\n");

    string Write(string entry, int size)
    {
        foreach (var item in kernel.Shared)
        {
            var (shared, type) = (item.Key, item.Value);
            var address = Long();
            memory.Append($"    .shared .align 8 .b8 {shared}_[{type.Size}];\n");
            Line($"mov.u64 {address}, {shared}_");
            global.Add(shared, new Place.Memory(type, "shared", address, 0));
        }

        Given("state", new CudaType.Pointer(CudaType.ULong, "global"));
        Given("script", new CudaType.Pointer(CudaType.UInt, "global"));
        Given("status", new CudaType.Pointer(CudaType.ULong, "global"));
        Given("counter", new CudaType.Pointer(CudaType.UInt, "global"));
        Given("handle", CudaType.ULong);
        Given("rule", CudaType.UInt);
        var (thread, lane, warp) = (Word(), Word(), Word());
        Line($"mov.u32 {thread}, %tid.x");
        Line($"and.b32 {lane}, {thread}, 31");
        Line($"shr.u32 {warp}, {thread}, 5");
        global.Add("tid", new Place.Registers(CudaType.UInt, [thread]));
        global.Add("lane", new Place.Registers(CudaType.UInt, [lane]));
        global.Add("warp", new Place.Registers(CudaType.UInt, [warp]));
        if (Said(kernel, FewerThreads) is not null)
        {
            var threads = Word();
            Line($"mov.u32 {threads}, {size}");
            global.Add("threads", new Place.Registers(CudaType.UInt, [threads]));
        }

        var (block, blocks) = (Word(), Word());
        Line($"mov.u32 {block}, %ctaid.x");
        Line($"mov.u32 {blocks}, %nctaid.x");
        global.Add("block", new Place.Registers(CudaType.UInt, [block]));
        global.Add("blocks", new Place.Registers(CudaType.UInt, [blocks]));
        foreach (var item in kernel.Own)
        {
            var (own, type) = (item.Key, item.Value);
            var variable = NewVariable(type, isChanged: true);
            global.Add(own, variable);
            Store(variable, Zero(type));
        }

        var end = Label();
        returning = (null, end);
        changes = [.. CudaFunction.ChangedBy(kernel.Main)];
        Write(kernel.Main, global);
        At(end);
        Line("ret");
        var text = new StringBuilder($"{entry}.param .u64 state, .param .u64 script, .param .u64 status, .param .u64 counter, .param .u64 handle, .param .u32 rule, .param .align 4 .b8 given[{4 * NumbersGiven}])\n{Limit(entry)}{{\n");
        return text.Append(Registers()).Append(memory).Append(code).Append("}\n").ToString();

        void Given(string parameter, CudaType type)
        {
            var register = Register(KindOf(type));
            Line($"ld.param.{Name(KindOf(type))} {register}, [{parameter}]");
            global.Add(parameter, new Place.Registers(type, [register]));
        }
    }

    // Functions that are called. They get where the state is, and then each number and pointer of their parameters.

    /// <summary>How a number or a pointer is given to a function. A truth is a whole number then.</summary>
    static string Given(CudaType leaf) => IsWide(KindOf(leaf)) ? "b64" : "b32";

    static string ResultOf(CudaType type, string name) => type.Leaves.Count == 1 ? $".param .{Given(type.Leaves[0])} {name}" : $".param .align 8 .b8 {name}[{8 * type.Leaves.Count}]";

    string Write(CudaFunction function)
    {
        var inner = new Scope(global);
        var state = Long();
        Line($"ld.param.b64 {state}, [state]");
        global.Add("state", new Place.Registers(new CudaType.Pointer(CudaType.ULong, "global"), [state]));
        var parameters = new List<string>();
        foreach (var (name, type) in function.Parameters)
        {
            var value = new Value(type, [.. type.Leaves.Select(leaf =>
            {
                parameters.Add($", .param .{Given(leaf)} p{parameters.Count}");
                return Taken($"p{parameters.Count - 1}", leaf);
            })]);
            inner.Add(name, NewVariable(name, value, function.Changes));
        }

        var result = NewVariable(function.Result!, isChanged: false);
        (returning, changes) = ((result, Label()), function.Changes);
        Write(function.Body, inner);
        At(returning.End);
        var made = Load(result);
        for (var i = 0; i < made.Parts.Count; i++) Line($"st.param.{Given(function.Result!.Leaves[i])} [result+{8 * i}], {(KindOf(function.Result.Leaves[i]) == 'b' ? Whole(made.Parts[i]) : made.Parts[i])}");
        Line("ret");
        return $".func ({ResultOf(function.Result!, "result")}) {Function}{function.Name}(.param .b64 state{string.Concat(parameters)})\n{{\n{Registers()}{memory}{code}}}\n";
    }

    /// <summary>What a function was given or gives back.</summary>
    string Taken(string parameter, CudaType leaf)
    {
        var register = Register(KindOf(leaf) == 'b' ? 'u' : KindOf(leaf));
        Line($"ld.param.{Given(leaf)} {register}, [{parameter}]");
        if (KindOf(leaf) != 'b') return register;
        var truth = Truth();
        Line($"setp.ne.u32 {truth}, {register}, 0");
        return truth;
    }

    Value CallApart(CudaFunction function, IReadOnlyList<CudaExpr> arguments, Scope scope)
    {
        List<(CudaType Leaf, string Part)> given = [];
        for (var i = 0; i < arguments.Count; i++)
        {
            var value = Convert(Evaluate(arguments[i], scope), function.Parameters[i].Type);
            given.AddRange(value.Type.Leaves.Zip(value.Parts, (leaf, part) => (leaf, KindOf(leaf) == 'b' ? Whole(part) : IsConstant(part) ? Moved(part, KindOf(leaf)) : part)));
        }

        // The names of what is given and taken back are not those of a function's own: the call may be inside one.
        code.Append("    {\n");
        Line(ResultOf(function.Result!, "got"));
        Line(".param .b64 own_state");
        Line($"st.param.b64 [own_state], {((Place.Registers)global.Find("state")!).Parts[0]}");
        for (var i = 0; i < given.Count; i++)
        {
            Line($".param .{Given(given[i].Leaf)} q{i}");
            Line($"st.param.{Given(given[i].Leaf)} [q{i}], {given[i].Part}");
        }

        Line($"call (got), {Function}{function.Name}, (own_state{string.Concat(given.Select((_, i) => $", q{i}"))})");
        var made = new Value(function.Result!, [.. function.Result!.Leaves.Select((leaf, i) => Taken($"got+{8 * i}", leaf))]);
        code.Append("    }\n");
        return made;
    }

    string Registers() => $"    .reg .b32 %r<{words + 1}>;\n    .reg .pred %p<{truths + 1}>;\n    .reg .b64 %d<{longs + 1}>;\n";

    // Values.

    static bool IsConstant(string part) => part[0] is not '%';

    /// <summary>A constant as the bits of a kind.</summary>
    static string Constant(string part, char kind)
    {
        var value = part[0] == '-' ? unchecked((ulong)long.Parse(part, CultureInfo.InvariantCulture)) : ulong.Parse(part, CultureInfo.InvariantCulture);
        return kind switch
        {
            'i' => unchecked((int)value).ToString(CultureInfo.InvariantCulture),
            'u' or 'f' => unchecked((uint)value).ToString(CultureInfo.InvariantCulture),
            'l' => unchecked((long)value).ToString(CultureInfo.InvariantCulture),
            _ => value.ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>A constant as an instruction takes it.</summary>
    static string Operand(string part) => IsConstant(part) && part.Length > 9 && part[0] != '-' ? $"0x{ulong.Parse(part, CultureInfo.InvariantCulture):X}U" : part;

    string TruthOf(bool value)
    {
        var result = Truth();
        Line($"setp.{(value ? "eq" : "ne")}.u32 {result}, 0, 0");
        return result;
    }

    Value Zero(CudaType type) => new(type, [.. type.Leaves.Select(l => KindOf(l) == 'b' ? TruthOf(false) : "0")]);

    Place NewVariable(CudaType type, bool isChanged)
    {
        var leaves = type.Leaves;
        if (type is CudaType.Array ? leaves.Count > InRegisters : HasLongArray(type)) return InMemory(type);
        List<string> registers = [.. leaves.Select(l => Register(KindOf(l)))];
        if (isChanged) changing.UnionWith(registers);
        return new Place.Registers(type, registers);
    }

    /// <summary>A variable that has a value from the beginning. If neither ever changes, it is that value.</summary>
    Place NewVariable(string name, Value value, HashSet<string> changes)
    {
        if (!changes.Contains(name) && value.Type is not CudaType.Array && !HasLongArray(value.Type) && !value.Parts.Any(changing.Contains)) return new Place.Registers(value.Type, value.Parts);
        var variable = NewVariable(value.Type, changes.Contains(name));
        Store(variable, value);
        return variable;
    }

    Place.Memory InMemory(CudaType type)
    {
        var (name, address) = ($"array{arrays++}_", Long());
        memory.Append($"    .local .align 8 .b8 {name}[{type.Size}];\n");
        Line($"mov.u64 {address}, {name}");
        return new Place.Memory(type, "local", address, 0);
    }

    static bool HasLongArray(CudaType type) => type switch
    {
        CudaType.Array array => array.Leaves.Count > InRegisters,
        CudaType.Struct all => all.Fields.Any(f => HasLongArray(f.Type)),
        _ => false,
    };

    void Move(string to, string from, char kind)
    {
        if (to == from) return;
        Line(kind == 'b' ? $"and.pred {to}, {from}, {from}" : $"mov.{Bits(kind)} {to}, {Operand(from)}");
    }

    static string Address(Place.Memory memory, int leaf) => $"[{memory.Address}+{memory.Offset + memory.Type.Offsets[leaf]}]";

    void Store(Place place, Value value)
    {
        var leaves = place.Type.Leaves;
        switch (place)
        {
            case Place.Registers registers:
                // A value may be made of the very registers that change.
                var from = value.Parts.ToList();
                for (var i = 0; i < leaves.Count && leaves.Count > 1; i++)
                    if (from[i] != registers.Parts[i] && registers.Parts.Contains(from[i]))
                    {
                        var kept = Register(KindOf(leaves[i]));
                        Move(kept, from[i], KindOf(leaves[i]));
                        from[i] = kept;
                    }

                for (var i = 0; i < leaves.Count; i++) Move(registers.Parts[i], from[i], KindOf(leaves[i]));
                break;

            case Place.Chosen chosen:
                for (var at = 0; at < chosen.Parts.Count / leaves.Count; at++)
                {
                    var isHere = Truth();
                    Line($"setp.eq.u32 {isHere}, {chosen.Index}, {at}");
                    for (var i = 0; i < leaves.Count; i++) Select(chosen.Parts[at * leaves.Count + i], value.Parts[i], chosen.Parts[at * leaves.Count + i], isHere, KindOf(leaves[i]));
                }

                break;

            case Place.Memory memory:
                for (var i = 0; i < leaves.Count; i++) StoreAt(memory, i, value.Parts[i], "st");
                break;
        }
    }

    void StoreAt(Place.Memory memory, int leaf, string part, string how)
    {
        var kind = KindOf(memory.Type.Leaves[leaf]);
        if (IsConstant(part)) part = Moved(part, kind);
        var bits = kind is 'c' or 'h' or 's' or 't' ? Name(kind) : Bits(kind);
        Line($"{Access(how, memory.Space)}.{bits} {Address(memory, leaf)}, {(kind == 'b' ? Whole(part) : part)}");
    }

    string Moved(string part, char kind)
    {
        var register = Register(kind);
        Move(register, part, kind);
        return register;
    }

    string Whole(string truth)
    {
        var word = Word();
        Line($"selp.b32 {word}, 1, 0, {truth}");
        return word;
    }

    /// <summary>The kind that a number in memory has in a register.</summary>
    static CudaType Widened(CudaType type) => KindOf(type) switch { 'c' or 's' => CudaType.Int, 'h' or 't' => CudaType.UInt, _ => type };

    Value Load(Place place, string how = "ld")
    {
        var leaves = place.Type.Leaves;
        switch (place)
        {
            case Place.Registers registers: return new(place.Type, registers.Parts);
            case Place.Chosen chosen:
            {
                var parts = chosen.Parts.Take(leaves.Count).ToList();
                for (var at = 1; at < chosen.Parts.Count / leaves.Count; at++)
                {
                    var isHere = Truth();
                    Line($"setp.eq.u32 {isHere}, {chosen.Index}, {at}");
                    for (var i = 0; i < leaves.Count; i++)
                    {
                        var result = Register(KindOf(leaves[i]));
                        Select(result, chosen.Parts[at * leaves.Count + i], parts[i], isHere, KindOf(leaves[i]));
                        parts[i] = result;
                    }
                }

                return new(place.Type, parts);
            }

            case Place.Memory memory:
                return new(Widened(place.Type), [.. leaves.Select((leaf, i) =>
                {
                    var kind = KindOf(leaf);
                    var register = Register(kind == 'b' ? 'u' : kind);
                    Line($"{Access(how, memory.Space)}.{(kind == 'b' ? "b32" : kind is 'c' or 'h' or 's' or 't' ? Name(kind) : Bits(kind))} {register}, {Address(memory, i)}");
                    if (kind != 'b') return register;
                    var truth = Truth();
                    Line($"setp.ne.u32 {truth}, {register}, 0");
                    return truth;
                })]);
            default: throw new NotSupportedException(place.GetType().Name);
        }
    }

    /// <summary>How memory is read or written. What other threads change is never taken from what a thread has read before.</summary>
    static string Access(string how, string space) => space != "live" ? $"{how}.{space}" : how is "ld" or "st" ? $"{how}.volatile.global" : $"{how}.global";

    void Select(string result, string ifTrue, string ifFalse, string condition, char kind)
    {
        if (kind != 'b')
        {
            Line($"selp.{Bits(kind)} {result}, {Operand(ifTrue)}, {Operand(ifFalse)}, {condition}");
            return;
        }

        var (first, second, not) = (Truth(), Truth(), Truth());
        Line($"and.pred {first}, {condition}, {ifTrue}");
        Line($"not.pred {not}, {condition}");
        Line($"and.pred {second}, {not}, {ifFalse}");
        Line($"or.pred {result}, {first}, {second}");
    }

    /// <summary>A value in registers of its own, which nothing changes.</summary>
    Value Kept(Value value) => new(value.Type, [.. value.Parts.Select((part, i) => changing.Contains(part) ? Moved(part, KindOf(value.Type.Leaves[i])) : part)]);

    Value Convert(Value value, CudaType? to)
    {
        if (to is null || value.Type == to || value.Type is not (CudaType.Number or CudaType.Pointer)) return value;
        var (from, kind, part) = (value.Kind, KindOf(to), value.Only);

        // Small numbers have 32 bits in registers.
        if (kind is 'c' or 'h' or 's' or 't')
        {
            var small = Convert(value, CudaType.UInt).Only;
            var cut = Word();
            Line(kind is 'c' or 's' ? $"bfe.s32 {cut}, {Operand(small)}, 0, {(kind == 'c' ? 8 : 16)}" : $"and.b32 {cut}, {Operand(small)}, {(kind == 'h' ? 255 : 65535)}");
            return new(Widened(to), [cut]);
        }

        if (from == 'b')
        {
            var whole = new Value(CudaType.UInt, [Whole(part)]);
            return Convert(whole, to);
        }

        if (kind == 'b')
        {
            var truth = Truth();
            Line(from is 'f' or 'd' ? throw new NotSupportedException("A number with a fraction as a condition.") : $"setp.ne.{Name(from)} {truth}, {(IsConstant(part) ? Moved(part, from) : part)}, 0");
            return new(to, [truth]);
        }

        if (IsConstant(part) && (IsWhole(kind) || kind == 'p')) return new(to, [Constant(part, kind)]);
        if (IsConstant(part)) part = Moved(part, from);
        if (kind == 'p' || from == 'p')
        {
            if (IsWide(from) && IsWide(kind)) return new(to, [part]);
            throw new NotSupportedException("A pointer from fewer than 64 bits.");
        }

        if (IsWhole(from) && IsWhole(kind) && IsWide(from) == IsWide(kind)) return new(to, [part]);
        var result = Register(kind);
        if (IsWhole(from) && IsWhole(kind)) Line(IsWide(kind) ? $"cvt.{Name(from == 'i' ? 'l' : 'm')}.{Name(from)} {result}, {part}" : $"cvt.u32.u64 {result}, {part}");
        else Line($"cvt.{(IsWhole(kind) ? "rzi." : from == 'f' && kind == 'd' ? "" : "rn.")}{Name(kind)}.{Name(from)} {result}, {part}");
        return new(to, [result]);
    }

    // Statements.

    void Write(CudaStatement statement, Scope scope)
    {
        switch (statement)
        {
            case CudaStatement.Block block:
                var inner = new Scope(scope);
                foreach (var one in block.Statements) Write(one, inner);
                break;

            case CudaStatement.Declare { IsInMemory: true } array: scope.Add(array.Name, InMemory(array.Type!)); break;

            case CudaStatement.Declare declare:
            {
                var value = declare.Value is null ? null : Convert(Evaluate(declare.Value, scope), declare.Type);
                if (declare.Type is { } type && value is null)
                {
                    var variable = NewVariable(Widened(type), isChanged: true);
                    Store(variable, Zero(variable.Type));
                    scope.Add(declare.Name, variable);
                    break;
                }

                scope.Add(declare.Name, NewVariable(declare.Name, value!, changes));
                break;
            }

            case CudaStatement.Assign assign:
            {
                var place = PlaceOf(assign.Target, scope);
                var value = Evaluate(assign.Value, scope);
                if (assign.Operator != "") value = Operate(assign.Operator, Load(place), value);
                Store(place, Convert(value, Widened(place.Type)));
                break;
            }

            case CudaStatement.Do run: Evaluate(run.Value, scope); break;

            case CudaStatement.If choice:
            {
                // What only jumps away needs no other jump around it.
                var (asked, isNot) = choice.Condition is CudaExpr.Unary { Operator: '!' } not ? (not.Value, "") : (choice.Condition, "!");
                var condition = Condition(asked, scope);
                if (choice.Else is null && JumpOf(choice.Then) is { } target)
                {
                    Line($"@{(isNot == "" ? "!" : "")}{condition} bra {target}");
                    break;
                }

                var (otherwise, end) = (Label(), Label());
                Line($"@{isNot}{condition} bra {otherwise}");
                Write(choice.Then, new(scope));
                if (choice.Else is not null) Line($"bra {end}");
                At(otherwise);
                if (choice.Else is null) break;
                Write(choice.Else, new(scope));
                At(end);
                break;
            }

            case CudaStatement.Loop loop:
            {
                var outer = new Scope(scope);
                if (loop.First is not null) Write(loop.First, outer);
                var (top, next, end) = (Label(), Label(), Label());
                At(top);
                if (loop.Condition is not null) Line($"@!{Condition(loop.Condition, new(outer))} bra {end}");
                breaks.Push(end);
                continues.Push(next);
                Write(loop.Body, new(outer));
                breaks.Pop();
                continues.Pop();
                At(next);
                if (loop.Next is not null) Write(loop.Next, new(outer));
                Line($"bra {top}");
                At(end);
                break;
            }

            case CudaStatement.Return end:
                if (end.Value is not null) Store(returning.Result!, Convert(Evaluate(end.Value, scope), returning.Result!.Type));
                Line($"bra {returning.End}");
                break;
            case CudaStatement.Break: Line($"bra {breaks.Peek()}"); break;
            case CudaStatement.Continue: Line($"bra {continues.Peek()}"); break;
            default: throw new NotSupportedException(statement.GetType().Name);
        }
    }

    /// <summary>Where a statement goes that does nothing else.</summary>
    string? JumpOf(CudaStatement statement) => statement switch
    {
        CudaStatement.Block { Statements: [var only] } => JumpOf(only),
        CudaStatement.Return { Value: null } => returning.End,
        CudaStatement.Break => breaks.Peek(),
        CudaStatement.Continue => continues.Peek(),
        _ => null,
    };

    string Condition(CudaExpr expr, Scope scope) => Convert(Evaluate(expr, scope), CudaType.Truth).Only;

    // Expressions.

    Place PlaceOf(CudaExpr expr, Scope scope)
    {
        switch (expr)
        {
            case CudaExpr.Name name when scope.Find(name.Text) is { } known: return known;
            case CudaExpr.Name name when !kernel.Constants.ContainsKey(name.Text): throw new NotSupportedException($"A kernel uses {name.Text}, which it does not have.");

            case CudaExpr.Unary { Operator: '*' } behind: return Behind(Evaluate(behind.Value, scope), new(CudaType.Int, ["0"]));

            case CudaExpr.Field field:
            {
                var of = PlaceOf(field.Of, scope);
                var (type, first, offset) = FieldOf(of.Type, field.Text);
                return of switch
                {
                    Place.Registers registers => new Place.Registers(type, [.. registers.Parts.Skip(first).Take(type.Leaves.Count)]),
                    Place.Memory memory => memory with { Type = type, Offset = memory.Offset + offset },
                    Place.Chosen chosen => new Place.Chosen(type, [.. chosen.Parts.Where((_, i) => i % chosen.Type.Leaves.Count is var at && at >= first && at < first + type.Leaves.Count)], chosen.Index),
                    _ => throw new NotSupportedException(of.GetType().Name),
                };
            }

            case CudaExpr.Index index:
            {
                var of = PlaceOf(index.Of, scope);
                var at = Evaluate(index.At, scope);
                if (of.Type is CudaType.Pointer) return Behind(Load(of), at);
                var array = (CudaType.Array)of.Type;
                var size = array.Of.Leaves.Count;
                switch (of)
                {
                    case Place.Memory memory: return Behind(new(new CudaType.Pointer(array.Of, memory.Space), [memory.Address]), at, memory.Offset);
                    case Place.Registers registers when IsConstant(at.Only):
                        return new Place.Registers(array.Of, [.. registers.Parts.Skip(int.Parse(at.Only, CultureInfo.InvariantCulture) * size).Take(size)]);
                    case Place.Registers registers: return new Place.Chosen(array.Of, registers.Parts, at.Only);
                    default: throw new NotSupportedException("An array of arrays in registers.");
                }
            }

            default:
                var made = Evaluate(expr, scope);
                return new Place.Registers(made.Type, made.Parts);
        }
    }

    /// <summary>What a pointer leads to, some elements further.</summary>
    Place.Memory Behind(Value pointer, Value at, long offset = 0)
    {
        var type = (CudaType.Pointer)pointer.Type;
        var size = type.Of.Size;
        if (IsConstant(at.Only)) return new(type.Of, type.Space, pointer.Only, offset + long.Parse(Constant(at.Only, 'l'), CultureInfo.InvariantCulture) * size);
        var address = Long();
        if (IsWide(at.Kind)) Line($"mad.lo.s64 {address}, {at.Only}, {size}, {pointer.Only}");
        else Line($"mad.wide.{Name(at.Kind)} {address}, {at.Only}, {size}, {pointer.Only}");
        return new(type.Of, type.Space, address, offset);
    }

    static (CudaType Type, int First, int Offset) FieldOf(CudaType type, string name)
    {
        var first = 0;
        foreach (var field in ((CudaType.Struct)type).Fields)
        {
            if (field.Name == name) return (field.Type, first, type.Offsets[first]);
            first += field.Type.Leaves.Count;
        }

        throw new NotSupportedException($"A kernel uses the field {name}, which {type} does not have.");
    }

    Value Evaluate(CudaExpr expr, Scope scope)
    {
        switch (expr)
        {
            case CudaExpr.Literal literal: return new(literal.Type, [literal.Type == CudaType.Truth ? TruthOf(literal.Value == "1") : Constant(literal.Value, literal.Type.Kind)]);
            case CudaExpr.Name name when scope.Find(name.Text) is null && kernel.Constants.TryGetValue(name.Text, out var constant):
            {
                if (constant is CudaExpr.Literal) return Evaluate(constant, global);
                if (scope.Constant(name.Text) is { } known) return known;
                var made = Evaluate(constant, new(global));
                scope.Remember(name.Text, made);
                return made;
            }

            case CudaExpr.Name or CudaExpr.Field or CudaExpr.Index or CudaExpr.Unary { Operator: '*' }: return Load(PlaceOf(expr, scope));
            case CudaExpr.Cast cast: return Convert(Evaluate(cast.Value, scope), cast.Type);

            case CudaExpr.Unary { Operator: '&' } address:
            {
                var memory = (Place.Memory)PlaceOf(address.Value, scope);
                var type = new CudaType.Pointer(memory.Type, memory.Space);
                if (memory.Offset == 0) return new(type, [memory.Address]);
                var result = Long();
                Line($"add.s64 {result}, {memory.Address}, {memory.Offset}");
                return new(type, [result]);
            }

            case CudaExpr.Unary unary:
            {
                var value = Evaluate(unary.Value, scope);
                if (unary.Operator == '!')
                {
                    var not = Truth();
                    Line($"not.pred {not}, {Convert(value, CudaType.Truth).Only}");
                    return new(CudaType.Truth, [not]);
                }

                if (IsConstant(value.Only))
                {
                    var number = unchecked((ulong)long.Parse(Constant(value.Only, 'l'), CultureInfo.InvariantCulture));
                    number = unary.Operator == '-' ? unchecked(0 - number) : ~number;
                    return new(value.Type, [Constant(number.ToString(CultureInfo.InvariantCulture), value.Kind)]);
                }

                var result = Register(value.Kind);
                Line(unary.Operator == '~' ? $"not.{Bits(value.Kind)} {result}, {value.Only}"
                    : value.Kind is 'f' or 'd' ? $"xor.{Bits(value.Kind)} {result}, {value.Only}, {(value.Kind == 'f' ? "0x80000000" : "0x8000000000000000")}"
                    : $"neg.{(IsWide(value.Kind) ? "s64" : "s32")} {result}, {value.Only}");
                return new(value.Type, [result]);
            }

            case CudaExpr.Binary { Operator: "&&" or "||" } both when CanWait(both.Right):
            {
                // The right side costs something or is not allowed, and so is done only if it is needed.
                var (result, end) = (Truth(), Label());
                Move(result, Condition(both.Left, scope), 'b');
                Line($"@{(both.Operator == "&&" ? "!" : "")}{result} bra {end}");
                Move(result, Condition(both.Right, new(scope)), 'b');
                At(end);
                return new(CudaType.Truth, [result]);
            }

            case CudaExpr.Binary binary:
            {
                // What the left side read must not change while the right side is found.
                var left = Evaluate(binary.Left, scope);
                if (HasEffect(binary.Right)) left = Kept(left);
                return Operate(binary.Operator, left, Evaluate(binary.Right, scope));
            }

            // One number of memory or a constant, as for a row that may be missing. An instruction can be left out by itself, without a way around it.
            case CudaExpr.Choice { IfTrue: CudaExpr.Index { Of: CudaExpr.Name column } entry, IfFalse: CudaExpr.Literal other } choice when !CanWait(entry.At) && !CanWait(choice.Condition) && IsNumbers(column.Text, scope):
            {
                var condition = Condition(choice.Condition, scope);
                var memory = (Place.Memory)PlaceOf(entry, scope);
                var (type, stored) = (Widened(memory.Type), KindOf(memory.Type));
                var result = Register(KindOf(type));
                Move(result, Convert(Evaluate(other, scope), type).Only, KindOf(type));
                Line($"@{condition} {Access("ld", memory.Space)}.{(stored is 'c' or 'h' or 's' or 't' ? Name(stored) : Bits(stored))} {result}, {Address(memory, 0)}");
                return new(type, [result]);
            }

            case CudaExpr.Choice choice when CanWait(choice.IfTrue) || CanWait(choice.IfFalse):
            {
                // Which kind the result has is known only from both sides, so each side is written apart first.
                var condition = Condition(choice.Condition, scope);
                var (otherwise, end, start) = (Label(), Label(), code.Length);
                var ifTrue = Evaluate(choice.IfTrue, new(scope));
                var first = code.ToString(start, code.Length - start);
                code.Length = start;
                var ifFalse = Evaluate(choice.IfFalse, new(scope));
                var second = code.ToString(start, code.Length - start);
                code.Length = start;
                var type = Common(ifTrue, ifFalse);
                var result = new Place.Registers(type, [.. type.Leaves.Select(l => Register(KindOf(l)))]);
                Line($"@!{condition} bra {otherwise}");
                code.Append(first);
                Store(result, Convert(ifTrue, type));
                Line($"bra {end}");
                At(otherwise);
                code.Append(second);
                Store(result, Convert(ifFalse, type));
                At(end);
                return Load(result);
            }

            case CudaExpr.Choice choice:
            {
                var condition = Condition(choice.Condition, scope);
                var (ifTrue, ifFalse) = (Evaluate(choice.IfTrue, scope), Evaluate(choice.IfFalse, scope));
                var type = Common(ifTrue, ifFalse);
                (ifTrue, ifFalse) = (Convert(ifTrue, type), Convert(ifFalse, type));
                return new(type, [.. type.Leaves.Select((leaf, i) =>
                {
                    var result = Register(KindOf(leaf));
                    Select(result, ifTrue.Parts[i], ifFalse.Parts[i], condition, KindOf(leaf));
                    return result;
                })]);
            }

            case CudaExpr.Call call: return Call(call, scope);
            default: throw new NotSupportedException(expr.GetType().Name);
        }
    }

    /// <summary>Whether a name is a pointer to numbers.</summary>
    bool IsNumbers(string name, Scope scope) =>
        (scope.Find(name)?.Type ?? (kernel.Constants.TryGetValue(name, out var constant) && constant is CudaExpr.Cast cast ? cast.Type : null)) is CudaType.Pointer { Of: CudaType.Number of } && of != CudaType.Truth;

    /// <summary>Whether an expression is better not computed unless it is needed.</summary>
    static bool CanWait(CudaExpr expr) => expr switch
    {
        CudaExpr.Index or CudaExpr.Unary { Operator: '*' } => true,
        CudaExpr.Call call => call.Function is not ("min" or "max" or "popc" or "clz" or "ctz") || call.Arguments.Any(CanWait),
        CudaExpr.Binary binary => CanWait(binary.Left) || CanWait(binary.Right),
        CudaExpr.Choice choice => CanWait(choice.Condition) || CanWait(choice.IfTrue) || CanWait(choice.IfFalse),
        CudaExpr.Unary unary => CanWait(unary.Value),
        CudaExpr.Cast cast => CanWait(cast.Value),
        CudaExpr.Field field => CanWait(field.Of),
        _ => false,
    };

    bool HasEffect(CudaExpr expr) => expr switch
    {
        CudaExpr.Call call => kernel.Functions.ContainsKey(call.Function) || call.Arguments.Any(HasEffect),
        CudaExpr.Binary binary => HasEffect(binary.Left) || HasEffect(binary.Right),
        CudaExpr.Choice choice => HasEffect(choice.Condition) || HasEffect(choice.IfTrue) || HasEffect(choice.IfFalse),
        CudaExpr.Unary unary => HasEffect(unary.Value),
        CudaExpr.Cast cast => HasEffect(cast.Value),
        CudaExpr.Field field => HasEffect(field.Of),
        CudaExpr.Index index => HasEffect(index.Of) || HasEffect(index.At),
        _ => false,
    };

    /// <summary>The type of two values together, as C has it.</summary>
    static CudaType Common(Value left, Value right)
    {
        if (left.Type == right.Type || left.Type is not CudaType.Number || right.Type is not CudaType.Number) return left.Type;
        const string Order = "biulmfd";
        return Order.IndexOf(left.Kind) >= Order.IndexOf(right.Kind) ? left.Type : right.Type;
    }

    Value Operate(string operation, Value left, Value right)
    {
        if (left.Type is CudaType.Pointer pointer && operation is "+" or "-" && right.Type is CudaType.Number)
        {
            if (operation == "-") right = Operate("-", new(CudaType.Long, ["0"]), right);
            var to = Behind(left, right);
            if (to.Offset == 0) return new(left.Type, [to.Address]);
            var further = Long();
            Line($"add.s64 {further}, {to.Address}, {to.Offset}");
            return new(pointer, [further]);
        }

        var isCompared = operation is "==" or "!=" or "<" or "<=" or ">" or ">=";
        if (operation is "<<" or ">>")
        {
            var by = Convert(right, CudaType.UInt);
            var shifted = Register(left.Kind);
            if (left.Kind == 'b') throw new NotSupportedException("A condition that is shifted.");
            Line($"{(operation == "<<" ? $"shl.{Bits(left.Kind)}" : $"shr.{Name(left.Kind)}")} {shifted}, {(IsConstant(left.Only) ? Moved(left.Only, left.Kind) : left.Only)}, {by.Only}");
            return new(left.Type, [shifted]);
        }

        var type = operation is "&&" or "||" ? CudaType.Truth : Common(left, right);
        var (a, b) = (Convert(left, type).Only, Convert(right, type).Only);
        var kind = KindOf(type);
        var result = isCompared || kind == 'b' ? Truth() : Register(kind);
        if (kind == 'b')
        {
            switch (operation)
            {
                case "==":
                    var differs = Truth();
                    Line($"xor.pred {differs}, {a}, {b}");
                    Line($"not.pred {result}, {differs}");
                    break;
                case "&" or "&&": Line($"and.pred {result}, {a}, {b}"); break;
                case "|" or "||": Line($"or.pred {result}, {a}, {b}"); break;
                case "^" or "!=": Line($"xor.pred {result}, {a}, {b}"); break;
                default: throw new NotSupportedException($"Conditions with {operation}.");
            }

            return new(CudaType.Truth, [result]);
        }

        if (kind is 'i' or 'u' && IsConstant(a) && IsConstant(b) && operation is "+" or "-" or "*")
        {
            var (x, y) = (unchecked((uint)long.Parse(a, CultureInfo.InvariantCulture)), unchecked((uint)long.Parse(b, CultureInfo.InvariantCulture)));
            return new(type, [Constant(unchecked(operation == "+" ? x + y : operation == "-" ? x - y : x * y).ToString(CultureInfo.InvariantCulture), kind)]);
        }

        // Two constants are never both in one instruction, and those with a fraction are given as bits.
        if (IsConstant(a)) a = Moved(a, kind);
        if (IsConstant(b) && kind is 'f' or 'd') b = Moved(b, kind);
        b = Operand(b);
        if (operation == "*" && kind is 'i' or 'u' && !IsConstant(b))
        {
            // The driver takes the lowest bits of a product of 32 bits for zeros if it knows that some bits of both numbers are ones, as they are
            // after an "or" (seen with 617.42). It does not do that where the product has 64 bits, and the lower half is the same.
            var whole = Long();
            Line($"mul.wide.u32 {whole}, {a}, {b}");
            Line($"cvt.u32.u64 {result}, {whole}");
            return new(type, [result]);
        }

        var name = Name(kind);
        var isFraction = kind is 'f' or 'd';
        Line(operation switch
        {
            "+" => $"add{(isFraction ? ".rn" : "")}.{name} {result}, {a}, {b}",
            "-" => $"sub{(isFraction ? ".rn" : "")}.{name} {result}, {a}, {b}",
            "*" => $"mul{(isFraction ? ".rn" : ".lo")}.{name} {result}, {a}, {b}",
            "/" => $"div{(isFraction ? ".rn" : "")}.{name} {result}, {a}, {b}",
            "%" => $"rem.{name} {result}, {a}, {b}",
            "&" => $"and.{Bits(kind)} {result}, {a}, {b}",
            "|" => $"or.{Bits(kind)} {result}, {a}, {b}",
            "^" => $"xor.{Bits(kind)} {result}, {a}, {b}",

            // Whatever is not a number differs from everything.
            _ => $"setp.{operation switch { "==" => "eq", "!=" => isFraction ? "neu" : "ne", "<" => "lt", "<=" => "le", ">" => "gt", _ => "ge" }}.{name} {result}, {a}, {b}",
        });
        return new(isCompared ? CudaType.Truth : type, [result]);
    }

    static readonly Value Nothing = new(CudaType.Truth, []);

    /// <summary>All threads of a warp.</summary>
    const string Everyone = "-1";

    Value Call(CudaExpr.Call call, Scope scope)
    {
        if (kernel.Functions.TryGetValue(call.Function, out var function)) return Call(function, call, scope);
        if (call.Function == "arg") return Argument(Evaluate(call.Arguments[0], scope));
        var values = call.Arguments.Select(a => Evaluate(a, scope)).ToList();
        if (call.Function.StartsWith("atomic", StringComparison.Ordinal)) return Change(call.Function, values);
        switch (call.Function)
        {
            case "sync": Line("bar.sync 0"); return Nothing;
            case "fence": Line("fence.sc.gpu"); return Nothing;
            case "pause": Line($"nanosleep.u32 {values[0].Only}"); return Nothing;
            case "clock":
            {
                var now = Long();
                Line($"mov.u64 {now}, %globaltimer");
                return new(CudaType.ULong, [now]);
            }

            // Tells the driver whether the loop goes on.
            case "goes_on":
                var goes = Reg(Convert(values[0], CudaType.UInt));
                code.Append($"    {{ .param .b64 a; .param .b32 b; st.param.b64 [a], {((Place.Registers)global.Find("handle")!).Parts[0]}; st.param.b32 [b], {goes}; call.uni cudaGraphSetConditional, (a, b); }}\n");
                return Nothing;

            // One of the numbers that came with the launch, wherever it is among them.
            case "given_at":
            {
                var (address, number) = (Long(), Word());
                Line($"mov.b64 {address}, given");
                Line($"mad.wide.u32 {address}, {Reg(Convert(values[0], CudaType.UInt))}, 4, {address}");
                Line($"ld.param.u32 {number}, [{address}]");
                return new(CudaType.UInt, [number]);
            }

            // Has a kernel of the same graph launched or left out, from now on.
            case "set_enabled":
                var (node, isOn) = (Reg(Convert(values[0], CudaType.ULong)), Reg(Convert(values[1], CudaType.UInt)));
                code.Append($"    {{ .param .b32 result; .param .b64 a; .param .b32 b; st.param.b64 [a], {node}; st.param.b32 [b], {isOn}; call.uni (result), {SetEnabled}, (a, b); }}\n");
                return Nothing;

            // The same for how many blocks it has.
            case "set_blocks":
                var (which, count) = (Reg(Convert(values[0], CudaType.ULong)), Reg(Convert(values[1], CudaType.UInt)));
                code.Append($"    {{ .param .b32 result; .param .b64 a; .param .align 4 .b8 b[12]; st.param.b64 [a], {which}; st.param.b32 [b], {count}; st.param.b32 [b+4], 1; st.param.b32 [b+8], 1; call.uni (result), {SetBlocks}, (a, b); }}\n");
                return Nothing;

            case "shuffle":
            {
                var lane = Convert(values[1], CudaType.UInt).Only;
                return new(values[0].Type, [.. values[0].Parts.Select((part, i) => Shuffled(part, KindOf(values[0].Type.Leaves[i]), lane))]);
            }

            case "ballot":
            {
                var mask = Word();
                Line($"vote.sync.ballot.b32 {mask}, {Convert(values[0], CudaType.Truth).Only}, {Everyone}");
                return new(CudaType.UInt, [mask]);
            }

            case "any" or "all":
            {
                var result = Truth();
                Line($"vote.sync.{call.Function}.pred {result}, {Convert(values[0], CudaType.Truth).Only}, {Everyone}");
                return new(CudaType.Truth, [result]);
            }

            case "match":
            {
                var mask = Word();
                Line($"match.any.sync.{Bits(values[0].Kind)} {mask}, {Reg(values[0])}, {Everyone}");
                return new(CudaType.UInt, [mask]);
            }

            case "min" or "max":
            {
                var type = Common(values[0], values[1]);
                var (a, b) = (Convert(values[0], type), Convert(values[1], type));
                var result = Register(a.Kind);
                Line($"{call.Function}.{Name(a.Kind)} {result}, {Reg(a)}, {Operand(b.Only)}");
                return new(type, [result]);
            }

            case "high":
            {
                var type = Common(values[0], values[1]);
                var (a, b) = (Convert(values[0], type), Convert(values[1], type));
                var result = Register(a.Kind);
                Line($"mul.hi.{Name(a.Kind)} {result}, {Reg(a)}, {Operand(b.Only)}");
                return new(type, [result]);
            }

            case "popc" or "clz" or "ctz":
            {
                var (part, bits, result) = (Reg(values[0]), Bits(values[0].Kind), Word());
                if (call.Function == "ctz")
                {
                    var turned = Register(values[0].Kind);
                    Line($"brev.{bits} {turned}, {part}");
                    part = turned;
                }

                Line($"{(call.Function == "popc" ? "popc" : "clz")}.{bits} {result}, {part}");
                return new(CudaType.Int, [result]);
            }

            case "read" or "acquire": return Load(Behind(values[0], new(CudaType.Int, ["0"])), call.Function == "read" ? "ld.volatile" : "ld.acquire.gpu");
            case "write" or "release":
            {
                var to = Behind(values[0], new(CudaType.Int, ["0"]));
                StoreAt(to, 0, Convert(values[1], Widened(to.Type)).Only, call.Function == "write" ? "st.volatile" : "st.release.gpu");
                return Nothing;
            }

            // The same bits as another kind of number.
            case "as_double": return new(CudaType.Double, [Reg(Convert(values[0], CudaType.ULong))]);
            case "as_float": return new(CudaType.Float, [Reg(Convert(values[0], CudaType.UInt))]);
            case "as_ulong": return new(CudaType.ULong, values[0].Parts);
            case "as_uint": return new(CudaType.UInt, values[0].Parts);
            default: throw new NotSupportedException($"A CUDA kernel calls {call.Function}, which there is not.");
        }
    }

    string Reg(Value value) => IsConstant(value.Only) ? Moved(value.Only, value.Kind) : value.Only;

    /// <summary>A number of the kernel's part of the script.</summary>
    Value Argument(Value at)
    {
        if (IsConstant(at.Only) && int.Parse(at.Only, CultureInfo.InvariantCulture) is < NumbersGiven and var known)
        {
            var word = Word();
            Line($"ld.param.u32 {word}, [given+{4 * known}]");
            return new(CudaType.UInt, [word]);
        }

        return Load(Behind(Load(global.Find("script")!), at));
    }

    string Shuffled(string part, char kind, string lane)
    {
        if (IsConstant(part)) return part;
        if (kind == 'b')
        {
            var truth = Truth();
            Line($"setp.ne.u32 {truth}, {Shuffled(Whole(part), 'u', lane)}, 0");
            return truth;
        }

        var result = Register(kind);
        if (!IsWide(kind))
        {
            Line($"shfl.sync.idx.b32 {result}, {part}, {lane}, 31, {Everyone}");
            return result;
        }

        var (low, high, first, second) = (Word(), Word(), Word(), Word());
        Line($"mov.b64 {{{low}, {high}}}, {part}");
        Line($"shfl.sync.idx.b32 {first}, {low}, {lane}, 31, {Everyone}");
        Line($"shfl.sync.idx.b32 {second}, {high}, {lane}, 31, {Everyone}");
        Line($"mov.b64 {result}, {{{first}, {second}}}");
        return result;
    }

    /// <summary>Changes a number in memory at once, and gives what it was.</summary>
    Value Change(string function, List<Value> values)
    {
        var to = Behind(values[0], new(CudaType.Int, ["0"]));
        var kind = KindOf(to.Type);
        var given = values.Skip(1).Select(v => Reg(Convert(v, to.Type))).ToList();
        var result = Register(kind);
        var order = function.EndsWith("Ordered", StringComparison.Ordinal) ? "acq_rel.gpu." : "";
        Line($"atom.{order}{(to.Space == "live" ? "global" : to.Space)}.{function.Replace("Ordered", "") switch
        {
            "atomicAdd" => $"add.{(IsWide(kind) ? "u64" : "u32")}",
            "atomicMin" => $"min.{Name(kind)}",
            "atomicMax" => $"max.{Name(kind)}",
            "atomicOr" => $"or.{Bits(kind)}",
            "atomicAnd" => $"and.{Bits(kind)}",
            "atomicExchange" => $"exch.{Bits(kind)}",
            "atomicCas" => $"cas.{Bits(kind)}",
            _ => throw new NotSupportedException($"A CUDA kernel calls {function}, which there is not."),
        }} {result}, {Address(to, 0)}, {string.Join(", ", given)}");
        return new(to.Type, [result]);
    }

    Value Call(CudaFunction function, CudaExpr.Call call, Scope scope)
    {
        if (called.IsApart(function.Name)) return CallApart(function, call.Arguments, scope);
        var inner = new Scope(global, scope);
        for (var i = 0; i < function.Parameters.Count; i++)
        {
            // A constant stays one, so that what it decides is decided now.
            var (name, type) = function.Parameters[i];
            inner.Add(name, NewVariable(name, Convert(Evaluate(call.Arguments[i], scope), type), function.Changes));
        }

        var (before, outer) = (returning, changes);
        var result = function.Result is null ? null : NewVariable(function.Result, isChanged: false);
        (returning, changes) = ((result, Label()), function.Changes);
        Write(function.Body, inner);
        At(returning.End);
        (returning, changes) = (before, outer);
        return result is null ? Nothing : Load(result);
    }
}

/// <summary>How many threads the blocks of a kernel have, usually and where rows are many.</summary>
readonly record struct BlockSize(int Usual, int Far);
