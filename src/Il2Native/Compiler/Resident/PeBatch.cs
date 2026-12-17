using System.Buffers.Binary;

namespace Il2Native.Compiler.Resident;

// One immutable upload. The directory contains only byte offsets and lengths.
// The executor discovers every PE-specific fact from the bytes on its own.
internal sealed class PeBatch
{
    internal const int RowWords = 8;
    internal int Count { get; }
    internal ReadOnlyMemory<byte> Bytes { get; }
    internal Compaction Diagnostics { get; }

    private PeBatch(int count, byte[] bytes)
    {
        Count = count;
        Bytes = bytes;
        Diagnostics = Compaction.Create(count);
    }

    internal static PeBatch Pack(byte[][] images)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Length == 0) throw new ArgumentException("Missing root assembly", nameof(images));
        int offset = checked(images.Length * 8);
        int size = offset;
        foreach (var image in images) size = checked(size + image.Length);
        var bytes = new byte[checked(size + 3) & ~3];
        for (int i = 0; i < images.Length; i++)
        {
            var image = images[i];
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i * 8), offset);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i * 8 + 4), image.Length);
            image.CopyTo(bytes, offset);
            offset = checked(offset + image.Length);
        }
        return new(images.Length, bytes);
    }

    internal uint[] ExecuteScalar()
    {
        var rows = new uint[checked(Count * RowWords)];
        var arena = Bytes.Span;
        for (int lane = 0; lane < Count; lane++)
        {
            int offset = BinaryPrimitives.ReadInt32LittleEndian(arena[(lane * 8)..]);
            int size = BinaryPrimitives.ReadInt32LittleEndian(arena[(lane * 8 + 4)..]);
            PeHeaders.Decode(arena.Slice(offset, size), rows.AsSpan(lane * RowWords, RowWords));
        }
        return rows;
    }

    internal uint[] CompactDiagnostics(ReadOnlySpan<uint> rows)
    {
        if (rows.Length != checked(Count * RowWords)) throw new ArgumentException("Invalid PE rows");
        var words = new uint[Diagnostics.WordCount];
        for (int lane = 0; lane < Count; lane++) words[lane] = rows[lane * RowWords];
        Compaction.ExecuteScalar(Diagnostics, words);
        return words[Diagnostics.Result..];
    }
}
