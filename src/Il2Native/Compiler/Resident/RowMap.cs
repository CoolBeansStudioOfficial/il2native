using System.Buffers.Binary;
using System.Text;
using System.Globalization;

namespace Il2Native.Compiler.Resident;

// One iteration sees the previous state and updates its own lane only.
internal interface IRowStep<T>
{
    void Apply(T index, scoped Span<T> state);
}

// Total operations on unsigned 32-bit lanes. Both arms of a selection must be safe
// to evaluate, including on inactive rows.
internal interface IWordOps<T>
{
    T Literal(uint value);
    T And(T a, T b);
    T Or(T a, T b);
    T Add(T a, T b);
    T Multiply(T a, T b);
    T IfFits(T start, T count, T stride, T limit, T yes, T no);
    // An optional exclusive queue tail is re-read after each step. Count remains a hard bound.
    void Fold<TStep>(T count, scoped Span<T> state, TStep step, int tailSlot = -1) where TStep : IRowStep<T>, allows ref struct;
    T ShiftLeft(T value, int bits);
    T ShiftRight(T value, int bits);
    T PopCount(T value);
    T Subtract(T a, T b);
    T IfEqual(T a, T b, T yes, T no);
    T IfLess(T a, T b, T yes, T no);
}

// Random access is confined to one lane's private output range. Speculative
// reads outside that range return zero. A producer must prove every live write.
internal interface IIndexedWords<T> : IWordOps<T>
{
    int Capacity { get; }
    T Load(T index);
    void Store(T index, T value, T enabled);
}

// Plan disjoint work in queue order, synchronize, then merge in the same
// order. Only the merge advances the head and extends or cancels the queue.
internal interface IWorker<T>
{
    void Run(T index);
}

internal interface IQueueWords<T> : IIndexedWords<T>
{
    void StoreByte(T offset, T value, T enabled);
    void Drain<TPlan, TWork, TJoin>(int width, scoped Span<T> state, int head, int tail,
        TPlan plan, TWork work, TJoin join)
        where TPlan : IRowStep<T>, allows ref struct
        where TWork : IWorker<T>, allows ref struct
        where TJoin : IRowStep<T>, allows ref struct;
}

internal readonly struct ScalarWords(uint[] storage, int start, int capacity) : IQueueWords<uint>
{
    public void Drain<TPlan, TWork, TJoin>(int width, scoped Span<uint> state, int head, int tail,
        TPlan plan, TWork work, TJoin join)
        where TPlan : IRowStep<uint>, allows ref struct
        where TWork : IWorker<uint>, allows ref struct
        where TJoin : IRowStep<uint>, allows ref struct
    {
        while (state[head] < state[tail])
        {
            uint count = Math.Min((uint)width, state[tail] - state[head]);
            Fold(count, state, plan);
            for (uint i = 0; i < count; i++) work.Run(i);
            Fold(count, state, join);
        }
    }

    // The source flag is carried in the offset. Reads remove it; effective
    // writes keep it, so the array's bounds check rejects the negative index.
    // A valid in-lane index cannot carry into or out of the flag bit.
    internal static ScalarWords Source(uint[] storage, int start, int capacity) =>
        new(storage, start | int.MinValue, capacity);
    public int Capacity => capacity;
    public uint Load(uint index) => index < (uint)capacity ? storage[(start & int.MaxValue) + (int)index] : 0;
    public void Store(uint index, uint value, uint enabled)
    {
        if (enabled != 0 && index < capacity) storage[start + (int)index] = value;
    }
    public void StoreByte(uint offset, uint value, uint enabled)
    {
        if (enabled == 0 || (offset >> 2) >= capacity) return;
        int shift = (int)(offset & 3) * 8;
        ref uint word = ref storage[start + (int)(offset >> 2)];
        word = (word & ~(255u << shift)) | ((value & 255u) << shift);
    }
    public uint Literal(uint value) => value;
    public uint And(uint a, uint b) => a & b;
    public uint Or(uint a, uint b) => a | b;
    public uint Add(uint a, uint b) => unchecked(a + b);
    public uint Multiply(uint a, uint b) => unchecked(a * b);
    public uint IfFits(uint start, uint count, uint stride, uint limit, uint yes, uint no) =>
        start + (ulong)count * stride <= limit ? yes : no;
    public void Fold<TStep>(uint count, scoped Span<uint> state, TStep step, int tailSlot = -1)
        where TStep : IRowStep<uint>, allows ref struct
    {
        for (uint i = 0; i < count && (tailSlot < 0 || i < state[tailSlot]); i++) step.Apply(i, state);
    }
    public uint ShiftLeft(uint value, int bits) => value << (bits & 31);
    public uint ShiftRight(uint value, int bits) => value >> (bits & 31);
    public uint PopCount(uint value) => (uint)System.Numerics.BitOperations.PopCount(value);
    public uint Subtract(uint a, uint b) => unchecked(a - b);
    public uint IfEqual(uint a, uint b, uint yes, uint no) => a == b ? yes : no;
    public uint IfLess(uint a, uint b, uint yes, uint no) => a < b ? yes : no;
}

// A gather is confined to the current lane's byte slice. An absent or truncated
// word yields zero. Consumers that admit zero as data must check bounds separately.
internal interface IByteSlice<T>
{
    T Length { get; }
    T Read8(T offset);
    T IndexOfZero(T start, T length);
    T Gather32(T start, T index, T stride);
}

internal readonly ref struct ScalarSlice(ReadOnlySpan<byte> source) : IByteSlice<uint>
{
    private readonly ReadOnlySpan<byte> bytes = source;
    public uint Length => (uint)bytes.Length;
    public uint Read8(uint offset) => offset < Length ? bytes[(int)offset] : 0u;
    public uint IndexOfZero(uint start, uint length) =>
        (ulong)start + length <= Length
            ? unchecked((uint)bytes.Slice((int)start, (int)length).IndexOf((byte)0)) : uint.MaxValue;

    public uint Gather32(uint start, uint index, uint stride)
    {
        ulong offset = start + (ulong)index * stride;
        return offset + 4 <= (ulong)bytes.Length
            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[(int)offset..]) : 0;
    }
}

internal sealed record RowShader(int[] InputWidths, int[] OutputWidths, string Code, bool UsesArena, int Parts = 1, int Team = 1);

// Specialize a map using symbolic inputs only. No inspection of program data.
// Each primitive emits one SSA value, so reusing a result never duplicates its computation.
internal sealed class WgslWords : IQueueWords<string>, IByteSlice<string>
{
    public int Capacity { get; private set; }
    private int team = 1;
    private int source = -1;

    public void Drain<TPlan, TWork, TJoin>(int width, scoped Span<string> state, int head, int tail,
        TPlan plan, TWork work, TJoin join)
        where TPlan : IRowStep<string>, allows ref struct
        where TWork : IWorker<string>, allows ref struct
        where TJoin : IRowStep<string>, allows ref struct
    {
        if (team != 1 || width < 2 || Parts != 1 || Capacity == 0)
            throw new InvalidOperationException("Expected one cooperative queue per workspace");
        team = width;
        for (int i = 0; i < state.Length; i++)
        {
            body.Append($"    var q{i} = {state[i]};\n");
            state[i] = $"q{i}";
        }
        body.Append("    loop {\n    if (worker == 0u) {\n");
        body.Append($"    batchCount = min({width}u, q{tail} - min(q{head}, q{tail}));\n");
        Fold("batchCount", state, plan);
        for (int i = 0; i < state.Length; i++) body.Append($"    q{i} = {state[i]};\n");
        body.Append("    }\n    storageBarrier();\n    let n = workgroupUniformLoad(&batchCount);\n");
        body.Append("    if (n == 0u) { break; }\n    if (worker < n) {\n");
        work.Run("worker");
        body.Append("    }\n    storageBarrier();\n    if (worker == 0u) {\n");
        for (int i = 0; i < state.Length; i++) state[i] = $"q{i}";
        Fold("n", state, join);
        for (int i = 0; i < state.Length; i++)
        {
            body.Append($"    q{i} = {state[i]};\n");
            state[i] = $"q{i}";
        }
        body.Append("    }\n    }\n    if (worker != 0u) { return; }\n");
    }

    internal int Parts { get; set; } = 1;
    // Indexed inputs share the kernel's instruction stream and symbol
    // namespace. Each view addresses only its own immutable binding.
    internal WgslWords BindSource(int width)
    {
        var view = new WgslWords
        {
            source = widths.Count, widths = widths, body = body, symbols = symbols, Capacity = width
        };
        widths.Add(width);
        return view;
    }

    internal void Reserve(int width)
    {
        if (source >= 0 || Capacity != 0 || width <= 0) throw new InvalidOperationException("Invalid indexed output");
        Capacity = width;
    }

    public string Load(string index)
    {
        if (source >= 0)
        {
            int width = widths[source];
            return Bind($"select(0u, src{source}[lane * {width}u + min({index}, {width - 1}u)], {index} < {width}u)");
        }
        if (Capacity == 0) throw new InvalidOperationException("Missing indexed output");
        return Bind($"select(0u, dst0[lane * {Capacity}u + min({index}, {Capacity - 1}u)], {index} < {Capacity}u)");
    }

    public void Store(string index, string value, string enabled)
    {
        if (source >= 0 || Capacity == 0) throw new InvalidOperationException("Missing indexed output");
        body.Append($"    if ({enabled} != 0u && {index} < {Capacity}u) {{ dst0[lane * {Capacity}u + {index}] = {value}; }}\n");
    }
    private bool byteWrites;
    public void StoreByte(string offset, string value, string enabled)
    {
        if (source >= 0 || Capacity == 0) throw new InvalidOperationException("Missing byte output");
        byteWrites = true;
        body.Append($"    put_byte(lane, {offset}, {value}, {enabled});\n");
    }

    private StringBuilder body = new();
    private List<int> widths = [];
    private sealed class Symbols { internal int Next; }
    private Symbols symbols = new();
    private bool usesArena;

    internal string[] Input(int width)
    {
        int slot = widths.Count;
        widths.Add(width);
        var fields = new string[width];
        for (int i = 0; i < width; i++)
            fields[i] = $"src{slot}[lane * {width}u + {i}u]";
        return fields;
    }

    private string Bind(string expression)
    {
        string name = $"v{symbols.Next++}";
        body.Append($"    let {name} = {expression};\n");
        return name;
    }

    public string Literal(uint value) => value.ToString(CultureInfo.InvariantCulture) + "u";
    public string And(string a, string b) => Bind($"{a} & {b}");
    public string Or(string a, string b) => Bind($"{a} | {b}");
    public string Add(string a, string b) => Bind($"{a} + {b}");
    public string Multiply(string a, string b) => Bind($"{a} * {b}");
    public string IfFits(string start, string count, string stride, string limit, string yes, string no) =>
        Bind($"select({no}, {yes}, {start} <= {limit} && ({stride} == 0u || {count} <= ({limit} - {start}) / max({stride}, 1u)))");

    public void Fold<TStep>(string count, scoped Span<string> state, TStep step, int tailSlot = -1)
        where TStep : IRowStep<string>, allows ref struct
    {
        string id = $"loop{symbols.Next++}";
        for (int i = 0; i < state.Length; i++)
            body.Append($"    var {id}s{i} = {state[i]};\n");
        string tail = tailSlot < 0 ? "" : $" && {id} < {id}s{tailSlot}";
        body.Append($"    for (var {id} = 0u; {id} < {count}{tail}; {id}++) {{\n");
        // Snapshot every input before committing results, including permutations.
        for (int i = 0; i < state.Length; i++) state[i] = Bind($"{id}s{i}");
        step.Apply(id, state);
        for (int i = 0; i < state.Length; i++)
        {
            body.Append($"    {id}s{i} = {state[i]};\n");
            state[i] = $"{id}s{i}";
        }
        body.Append("    }\n");
    }
    public string ShiftLeft(string value, int bits) => Bind($"{value} << {bits & 31}u");
    public string ShiftRight(string value, int bits) => Bind($"{value} >> {bits & 31}u");
    public string PopCount(string value) => Bind($"countOneBits({value})");
    public string Subtract(string a, string b) => Bind($"{a} - {b}");
    public string IfEqual(string a, string b, string yes, string no) =>
        Bind($"select({no}, {yes}, {a} == {b})");
    public string IfLess(string a, string b, string yes, string no) =>
        Bind($"select({no}, {yes}, {a} < {b})");

    public string Length
    {
        get
        {
            usesArena = true;
            return Bind("arena[lane * 2u + 1u]");
        }
    }

    public string Read8(string offset)
    {
        usesArena = true;
        return Bind($"read8(lane, {offset})");
    }

    public string IndexOfZero(string start, string length)
    {
        usesArena = true;
        return Bind($"index_of_zero(lane, {start}, {length})");
    }

    public string Gather32(string start, string index, string stride)
    {
        usesArena = true;
        return Bind($"gather32(lane, {start}, {index}, {stride})");
    }

    private const string Gather = """
        fn read8(lane: u32, offset: u32) -> u32 {
            if (offset >= arena[lane * 2u + 1u]) { return 0u; }
            let address = arena[lane * 2u] + offset;
            return (arena[address >> 2u] >> ((address & 3u) * 8u)) & 255u;
        }

        fn index_of_zero(lane: u32, start: u32, length: u32) -> u32 {
            let size = arena[lane * 2u + 1u];
            if (start > size || length > size - start) { return 0xffffffffu; }
            for (var i = 0u; i < length; i++) {
                if (read8(lane, start + i) == 0u) { return i; }
            }
            return 0xffffffffu;
        }

        fn gather32(lane: u32, start: u32, index: u32, stride: u32) -> u32 {
            let length = arena[lane * 2u + 1u];
            if (length < 4u || start > length - 4u ||
                (stride != 0u && index > (length - 4u - start) / stride)) { return 0u; }
            let address = arena[lane * 2u] + start + index * stride;
            let word = address >> 2u;
            let shift = (address & 3u) * 8u;
            if (shift == 0u) { return arena[word]; }
            return (arena[word] >> shift) | (arena[word + 1u] << (32u - shift));
        }

        """;

    internal RowShader Finish(string[] output) => FinishRows(output);

    internal RowShader FinishRows(params string[][] outputs)
    {
        var code = new StringBuilder();
        for (int i = 0; i < widths.Count; i++)
            code.Append($"@group(0) @binding({i}) var<storage, read> src{i}: array<u32>;\n");
        for (int i = 0; i < outputs.Length; i++)
            code.Append($"@group(0) @binding({widths.Count + i}) var<storage, read_write> dst{i}: array<u32>;\n");
        if (usesArena)
        {
            code.Append($"@group(0) @binding({widths.Count + outputs.Length}) var<storage, read> arena: array<u32>;\n");
            code.Append(Gather);
        }
        if (byteWrites)
        {
            code.Append($"const outputWords = {Capacity}u;\n");
            code.Append("""
                fn put_byte(lane: u32, offset: u32, value: u32, enabled: u32) {
                    if (enabled != 0u && (offset >> 2u) < outputWords) {
                        let pos = lane * outputWords + (offset >> 2u);
                        let shift = (offset & 3u) * 8u;
                        dst0[pos] = (dst0[pos] & ~(255u << shift)) | ((value & 255u) << shift);
                    }
                }

                """);
        }
        if (team > 1)
            code.Append("var<workgroup> batchCount: u32;\nfn apply_row(item: u32, worker: u32) {\n");
        else code.Append("fn apply_row(item: u32) {\n");
        code.Append($"    let lane = item / {Parts}u;\n    let part = item % {Parts}u;\n").Append(body);
        var sizes = new int[outputs.Length];
        for (int slot = 0; slot < outputs.Length; slot++)
        {
            var output = outputs[slot];
            if (slot == 0 && Capacity != 0)
            {
                if (output.Length != 0) throw new InvalidOperationException("Overlapping indexed output");
                sizes[slot] = Capacity;
                continue;
            }
            sizes[slot] = checked(output.Length * Parts);
            for (int i = 0; i < output.Length; i++)
            {
                if (output[i] is null) throw new InvalidOperationException("Unassigned map result");
                code.Append($"    dst{slot}[item * {output.Length}u + {i}u] = {output[i]};\n");
            }
        }
        code.Append("}\n");
        return new(widths.ToArray(), sizes, code.ToString(), usesArena, Parts, team);
    }
}
