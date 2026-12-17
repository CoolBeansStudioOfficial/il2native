using System.Buffers.Binary;
using System.Collections.Immutable;

namespace Il2Native.Compiler.Resident;

internal enum ImportStage { Headers, Metadata, EntryBodies, EntrySsa, Dependencies, InitializerBodies, VerifyClosure, Diagnostics }
internal sealed record ImportResult(uint[] Headers, uint[] Metadata, uint[] Bodies, uint[] Ssa,
    uint[] Dependencies, uint[] ModuleBodies, uint[] OwnerBodies, uint[] Closure, uint[] Diagnostics);

// One immutable upload. The directory contains only byte offsets and lengths.
// The executor discovers every PE-specific fact from the bytes on its own.
internal sealed class PeBatch
{
    internal const int RowWords = 8;
    internal int Count { get; }
    internal ReadOnlyMemory<byte> Bytes { get; }
    internal Compaction Diagnostics { get; }
    internal static RowShader ClosureMap => EntryClosure.Shader();
    internal static RowShader SsaMap => EntrySsa.Shader();
    internal static RowShader HeaderMap => PeHeaders.Shader();
    internal static RowShader MetadataMap => MetadataRows.Shader();
    internal static RowShader BodyMap => EntryBody.Shader();
    internal static RowShader DependencyMap => EntryDependencies.Shader();
    internal static RowShader ModuleMap => DependencyMethod.Shader(1);
    internal static RowShader OwnerMap => DependencyMethod.Shader(2);
    private static T Status<T>(ReadOnlySpan<T> row) => row[0];
    internal static RowShader StatusMap
    {
        get
        {
            var words = new WgslWords();
            return words.Finish([Status<string>(words.Input(RowWords))]);
        }
    }
    internal ImmutableArray<ImportStage> Stages { get; } =
        [ImportStage.Headers, ImportStage.Metadata, ImportStage.EntryBodies, ImportStage.EntrySsa,
            ImportStage.Dependencies, ImportStage.InitializerBodies, ImportStage.VerifyClosure, ImportStage.Diagnostics];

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
        uint[] headers = [], metadata = [], bodies = [], ssa = [], diagnostics = [];
        var signatures = new uint[checked(Count * 4)];
        var layouts = new uint[checked(Count * RowWords)];
        var dependencies = new uint[signatures.Length];
        var moduleBodies = new uint[layouts.Length];
        var ownerBodies = new uint[layouts.Length];
        var closure = new uint[layouts.Length];
        foreach (var stage in Stages)
        {
            switch (stage)
            {
                case ImportStage.Headers: headers = DecodeHeaders(); break;
                case ImportStage.Metadata: metadata = DecodeMetadata(headers, signatures, layouts); break;
                case ImportStage.EntryBodies: bodies = DecodeBodies(headers, metadata); break;
                case ImportStage.EntrySsa: ssa = DecodeSsa(metadata, signatures, bodies); break;
                case ImportStage.Dependencies:
                    for (int i = 0; i < Count; i++)
                        EntryDependencies.Scan(Image(i), metadata.AsSpan(i * 8, 8), layouts.AsSpan(i * 8, 8),
                            ssa.AsSpan(i * 8, 8), dependencies.AsSpan(i * 4, 4));
                    break;
                case ImportStage.InitializerBodies:
                    for (int i = 0; i < Count; i++)
                    {
                        var header = headers.AsSpan(i * RowWords, RowWords);
                        var tables = metadata.AsSpan(i * RowWords, RowWords);
                        DependencyMethod.Decode(Image(i), header, tables, dependencies[i * 4 + 1],
                            moduleBodies.AsSpan(i * RowWords, RowWords));
                        DependencyMethod.Decode(Image(i), header, tables, dependencies[i * 4 + 2],
                            ownerBodies.AsSpan(i * RowWords, RowWords));
                    }
                    break;
                case ImportStage.VerifyClosure:
                    for (int i = 0; i < Count; i++)
                        EntryClosure.Verify(signatures.AsSpan(i * 4, 4), bodies.AsSpan(i * 8, 8),
                            ssa.AsSpan(i * 8, 8), dependencies.AsSpan(i * 4, 4),
                            moduleBodies.AsSpan(i * 8, 8), ownerBodies.AsSpan(i * 8, 8), closure.AsSpan(i * 8, 8));
                    break;
                case ImportStage.Diagnostics: diagnostics = CompactDiagnostics(closure); break;
                default: throw new InvalidOperationException("Unknown import stage");
            }
        }
        return new(headers, metadata, bodies, ssa, dependencies, moduleBodies, ownerBodies, closure, diagnostics);
    }

    private uint[] DecodeHeaders()
    {
        var rows = new uint[checked(Count * RowWords)];
        for (int lane = 0; lane < Count; lane++)
            PeHeaders.Decode(Image(lane), rows.AsSpan(lane * RowWords, RowWords));
        return rows;
    }

    private uint[] DecodeMetadata(ReadOnlySpan<uint> headers, Span<uint> signatures, Span<uint> layouts)
    {
        if (headers.Length != checked(Count * RowWords)) throw new ArgumentException("Invalid PE rows");
        var rows = new uint[headers.Length];
        for (int lane = 0; lane < Count; lane++)
            MetadataRows.Decode(Image(lane), headers.Slice(lane * RowWords, RowWords),
                rows.AsSpan(lane * RowWords, RowWords), signatures.Slice(lane * 4, 4), layouts.Slice(lane * 8, 8));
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

    private uint[] DecodeSsa(ReadOnlySpan<uint> metadata, ReadOnlySpan<uint> signatures, ReadOnlySpan<uint> bodies)
    {
        var rows = new uint[checked(Count * RowWords)];
        for (int lane = 0; lane < Count; lane++)
        {
            int start = lane * RowWords;
            EntrySsa.Decode(Image(lane), metadata.Slice(start, RowWords), signatures.Slice(lane * 4, 4),
                bodies.Slice(start, RowWords), rows.AsSpan(start, RowWords));
        }
        return rows;
    }

    private uint[] CompactDiagnostics(ReadOnlySpan<uint> rows)
    {
        if (rows.Length != checked(Count * RowWords)) throw new ArgumentException("Invalid PE rows");
        var words = new uint[Diagnostics.WordCount];
        for (int lane = 0; lane < Count; lane++) words[lane] = Status(rows.Slice(lane * RowWords, RowWords));
        Compaction.ExecuteScalar(Diagnostics, words);
        return words[Diagnostics.Result..];
    }
}
