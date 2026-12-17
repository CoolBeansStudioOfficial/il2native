using System.Buffers.Binary;
using System.Text;
using System.Globalization;

namespace Il2Native.Compiler.Resident;

// Total operations on unsigned 32-bit lanes. Both arms of a selection must be safe
// to evaluate, including on inactive rows.
internal interface IWordOps<T>
{
    T Literal(uint value);
    T And(T a, T b);
    T Or(T a, T b);
    T Add(T a, T b);
    T ShiftLeft(T value, int bits);
    T Subtract(T a, T b);
    T IfEqual(T a, T b, T yes, T no);
    T IfLess(T a, T b, T yes, T no);
}

internal readonly struct ScalarWords : IWordOps<uint>
{
    public uint Literal(uint value) => value;
    public uint And(uint a, uint b) => a & b;
    public uint Or(uint a, uint b) => a | b;
    public uint Add(uint a, uint b) => unchecked(a + b);
    public uint ShiftLeft(uint value, int bits) => value << (bits & 31);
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
    T Gather32(T start, T index, T stride);
}

internal readonly ref struct ScalarSlice(ReadOnlySpan<byte> source) : IByteSlice<uint>
{
    private readonly ReadOnlySpan<byte> bytes = source;
    public uint Length => (uint)bytes.Length;
    public uint Read8(uint offset) => offset < Length ? bytes[(int)offset] : 0u;

    public uint Gather32(uint start, uint index, uint stride)
    {
        ulong offset = start + (ulong)index * stride;
        return offset + 4 <= (ulong)bytes.Length
            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[(int)offset..]) : 0;
    }
}

internal sealed record RowShader(int[] InputWidths, int OutputWidth, string Code, bool UsesArena);

// Specialize a map using symbolic inputs only. No inspection of program data.
// Each primitive emits one SSA value, so reusing a result never duplicates its computation.
internal sealed class WgslWords : IWordOps<string>, IByteSlice<string>
{
    private readonly StringBuilder body = new();
    private readonly List<int> widths = [];
    private int next;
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
        string name = $"v{next++}";
        body.Append($"    let {name} = {expression};\n");
        return name;
    }

    public string Literal(uint value) => value.ToString(CultureInfo.InvariantCulture) + "u";
    public string And(string a, string b) => Bind($"{a} & {b}");
    public string Or(string a, string b) => Bind($"{a} | {b}");
    public string Add(string a, string b) => Bind($"{a} + {b}");
    public string ShiftLeft(string value, int bits) => Bind($"{value} << {bits & 31}u");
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

    internal RowShader Finish(ReadOnlySpan<string> output)
    {
        var code = new StringBuilder();
        for (int i = 0; i < widths.Count; i++)
            code.Append($"@group(0) @binding({i}) var<storage, read> src{i}: array<u32>;\n");
        code.Append($"@group(0) @binding({widths.Count}) var<storage, read_write> dst: array<u32>;\n");
        if (usesArena)
        {
            code.Append($"@group(0) @binding({widths.Count + 1}) var<storage, read> arena: array<u32>;\n");
            code.Append(Gather);
        }
        code.Append("fn apply_row(lane: u32) {\n").Append(body);
        for (int i = 0; i < output.Length; i++)
        {
            if (output[i] is null) throw new InvalidOperationException("Unassigned map result");
            code.Append($"    dst[lane * {output.Length}u + {i}u] = {output[i]};\n");
        }
        code.Append("}\n");
        return new(widths.ToArray(), output.Length, code.ToString(), usesArena);
    }
}
