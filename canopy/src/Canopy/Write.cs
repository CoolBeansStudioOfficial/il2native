namespace Canopy;

/// <summary>The bytes that the rows of a rule write, one row after another.</summary>
public sealed class Bytes
{
    readonly IEnumerable<Write> rows;

    internal Bytes(IEnumerable<Write> rows) => this.rows = rows;

    /// <summary>Computes every size, then every position, then writes each row in its place.</summary>
    internal byte[] ToArray(Action<long> reserve)
    {
        var written = rows.Select(row => row.Content).ToList();
        var size = written.Sum(content => (long)content.Length);
        reserve(size);
        var output = new byte[size];
        var position = 0;
        foreach (var content in written)
        {
            content.CopyTo(output.AsMemory(position));
            position += content.Length;
        }

        return output;
    }
}

/// <summary>
/// Describes the bytes one row writes. The description gives both their number and their content. <c>+</c> puts one
/// description after another.
/// </summary>
public readonly struct Write
{
    readonly ReadOnlyMemory<byte> content;

    Write(ReadOnlyMemory<byte> content) => this.content = content;

    internal ReadOnlyMemory<byte> Content => content;

    /// <summary>How many bytes it is, such as for a length that is written before them.</summary>
    public int Size => content.Length;

    /// <summary>No bytes.</summary>
    public static Write Nothing => default;

    /// <summary>One description after another.</summary>
    public static Write operator +(Write first, Write second) =>
        new((byte[])[.. first.content.Span, .. second.content.Span]);

    /// <summary>One byte.</summary>
    public static Write Byte(byte value) => new((byte[])[value]);

    /// <summary>Two bytes, the lowest first.</summary>
    public static Write UInt16(ushort value) => LowestFirst(value, 2);

    /// <summary>Four bytes, the lowest first.</summary>
    public static Write UInt32(uint value) => LowestFirst(value, 4);

    /// <summary>Eight bytes, the lowest first.</summary>
    public static Write UInt64(ulong value) => LowestFirst(value, 8);

    /// <summary>The shortest unsigned LEB128 form.</summary>
    public static Write Unsigned(ulong value)
    {
        var bytes = new List<byte>();
        for (; value > 0x7F; value >>= 7) bytes.Add((byte)(value | 0x80));
        bytes.Add((byte)value);
        return new(bytes.ToArray());
    }

    /// <summary>The shortest signed LEB128 form.</summary>
    public static Write Signed(long value)
    {
        var bytes = new List<byte>();
        for (; value is < -64 or > 63; value >>= 7) bytes.Add((byte)(value | 0x80));
        bytes.Add((byte)(value & 0x7F));
        return new(bytes.ToArray());
    }

    /// <summary>A constant text in UTF-8, such as a word of a format.</summary>
    public static Write Text(string constant) => new(System.Text.Encoding.UTF8.GetBytes(constant));

    /// <summary>The bytes of a range.</summary>
    public static Write Bytes(Range<byte> bytes) =>
        new(Scalar.Access.Slice(bytes));

    static Write LowestFirst(ulong value, int size)
    {
        var bytes = new byte[size];
        for (var i = 0; i < size; i++) bytes[i] = (byte)(value >> (8 * i));
        return new(bytes);
    }
}
