using System.Buffers.Binary;
using System.Collections.Immutable;

namespace Il2Native.Compiler.Resident;

internal enum ImportStage { Headers, Metadata, EntryBodies, Diagnostics }
internal sealed record ImportResult(uint[] Headers, uint[] Metadata, uint[] Bodies, uint[] Diagnostics);

// One immutable upload. The directory contains only byte offsets and lengths.
// The executor discovers every PE-specific fact from the bytes on its own.
internal sealed class PeBatch
{
    internal const int RowWords = 8;
    internal int Count { get; }
    internal ReadOnlyMemory<byte> Bytes { get; }
    internal Compaction Diagnostics { get; }
    internal ImmutableArray<ImportStage> Stages { get; } =
        [ImportStage.Headers, ImportStage.Metadata, ImportStage.EntryBodies, ImportStage.Diagnostics];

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

    private ReadOnlySpan<byte> Image(int lane)
    {
        var arena = Bytes.Span;
        int offset = BinaryPrimitives.ReadInt32LittleEndian(arena[(lane * 8)..]);
        int size = BinaryPrimitives.ReadInt32LittleEndian(arena[(lane * 8 + 4)..]);
        return arena.Slice(offset, size);
    }

    internal ImportResult ExecuteScalar()
    {
        uint[] headers = [], metadata = [], bodies = [], diagnostics = [];
        foreach (var stage in Stages)
        {
            switch (stage)
            {
                case ImportStage.Headers: headers = DecodeHeaders(); break;
                case ImportStage.Metadata: metadata = DecodeMetadata(headers); break;
                case ImportStage.EntryBodies: bodies = DecodeBodies(headers, metadata); break;
                case ImportStage.Diagnostics: diagnostics = CompactDiagnostics(bodies); break;
                default: throw new InvalidOperationException("Unknown import stage");
            }
        }
        return new(headers, metadata, bodies, diagnostics);
    }

    private uint[] DecodeHeaders()
    {
        var rows = new uint[checked(Count * RowWords)];
        for (int lane = 0; lane < Count; lane++)
            PeHeaders.Decode(Image(lane), rows.AsSpan(lane * RowWords, RowWords));
        return rows;
    }

    private uint[] DecodeMetadata(ReadOnlySpan<uint> headers)
    {
        if (headers.Length != checked(Count * RowWords)) throw new ArgumentException("Invalid PE rows");
        var rows = new uint[headers.Length];
        for (int lane = 0; lane < Count; lane++)
            MetadataRows.Decode(Image(lane), headers.Slice(lane * RowWords, RowWords),
                rows.AsSpan(lane * RowWords, RowWords));
        return rows;
    }

    private uint[] DecodeBodies(ReadOnlySpan<uint> headers, ReadOnlySpan<uint> metadata)
    {
        var bodies = new uint[checked(Count * RowWords)];
        for (int lane = 0; lane < Count; lane++)
        {
            int start = lane * RowWords;
            EntryBody.Decode(Image(lane), headers.Slice(start, RowWords), metadata.Slice(start, RowWords),
                bodies.AsSpan(start, RowWords));
        }
        return bodies;
    }

    private uint[] CompactDiagnostics(ReadOnlySpan<uint> rows)
    {
        if (rows.Length != checked(Count * RowWords)) throw new ArgumentException("Invalid PE rows");
        var words = new uint[Diagnostics.WordCount];
        for (int lane = 0; lane < Count; lane++) words[lane] = rows[lane * RowWords];
        Compaction.ExecuteScalar(Diagnostics, words);
        return words[Diagnostics.Result..];
    }
}
