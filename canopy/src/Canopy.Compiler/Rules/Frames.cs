using System.Collections.Concurrent;
using System.IO.Compression;
using Canopy.Compiler.Division;

namespace Canopy.Compiler.Rules;

/// <summary>Which frame a kernel needs.</summary>
/// <param name="Which">For the CPU how deep its methods are in blocks, and for graphics cards which of several frames of the same kind it is.</param>
readonly record struct FrameKey(Target Target, Role Kernel, int Which);

/// <summary>
/// All frames. What the rules read of those that there are is in this assembly: tools/write-frames.cs writes it when Canopy builds itself,
/// and a test compares it with what the rules read today. Any other frame is read when it is first asked for. So is one whose text is not the
/// one that was stored.
/// </summary>
static class Frames
{
    const string Resource = "Canopy.Compiler.Rules.Frames.bin";

    /// <summary>The deepest that the methods of the CPU's kernels are stored for.</summary>
    const int StoredDepth = 3;

    /// <summary>What tells one asked frame from another.</summary>
    readonly record struct Text(Role Kernel, int Depth, ulong Hash, int Length);

    static readonly ConcurrentDictionary<FrameKey, IReadOnlyList<ReadSpot>> read = new();

    static readonly Lazy<IReadOnlyDictionary<Text, IReadOnlyList<ReadSpot>>> stored = new(Load);

    static FrameReader.Asked TextOf(FrameKey key) => key.Target switch
    {
        Target.Cpu => new(key.Kernel, CpuFrames.Of(key.Kernel), key.Which),
        Target.Cuda => new(key.Kernel, CudaFrames.Of(key.Kernel, key.Which), 0),
        _ => new(key.Kernel, WgslFrames.Of(key.Kernel, key.Which), 0),
    };

    // Returns of the line count nothing: the reader takes them out, and they are not the same wherever the source was.
    static Text NameOf(FrameReader.Asked frame)
    {
        var (hash, length) = (14695981039346656037UL, 0);
        foreach (var letter in frame.Text)
        {
            if (letter == '\r') continue;
            (hash, length) = ((hash ^ letter) * 1099511628211UL, length + 1);
        }

        return new(frame.Kernel, frame.Depth, hash, length);
    }

    /// <summary>Reads some frames together, but for those that were read before.</summary>
    public static void Read(IEnumerable<FrameKey> frames)
    {
        List<(FrameKey Key, FrameReader.Asked Asked)> missing = [];
        foreach (var key in frames.Distinct().Where(k => !read.ContainsKey(k)))
        {
            var asked = TextOf(key);
            if (stored.Value.TryGetValue(NameOf(asked), out var spots)) read.TryAdd(key, spots);
            else missing.Add((key, asked));
        }

        if (missing.Count == 0) return;
        foreach (var (one, spots) in missing.Zip(FrameReader.Read(missing.ConvertAll(m => m.Asked)))) read.TryAdd(one.Key, spots);
    }

    public static IReadOnlyList<ReadSpot> Of(FrameKey key) => read[key];

    /// <summary>All frames that are stored.</summary>
    static List<FrameReader.Asked> AllStored()
    {
        List<FrameKey> keys =
        [
            .. CpuFrames.Kernels.SelectMany(kernel => Enumerable.Range(0, StoredDepth + 1).Select(depth => new FrameKey(Target.Cpu, kernel, depth))),
            .. Enum.GetValues<Role>().SelectMany(kernel => CudaFrames.VariantsOf(kernel).Select(variant => new FrameKey(Target.Cuda, kernel, variant))),
            .. Enum.GetValues<Role>().SelectMany(kernel => WgslFrames.VariantsOf(kernel).Select(variant => new FrameKey(Target.WebGpu, kernel, variant))),
        ];

        // Kernels that have no frame for a back end have an empty one, and variants that say the same are there once.
        return [.. keys.Select(TextOf).Where(f => f.Text != "\n\0").DistinctBy(NameOf)];
    }

    /// <summary>What is stored: the places of all frames, as the rules read them now.</summary>
    public static byte[] Write()
    {
        var frames = AllStored();
        var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory))
        {
            writer.Write(frames.Count);
            foreach (var (frame, spots) in frames.Zip(FrameReader.Read(frames)))
            {
                var name = NameOf(frame);
                writer.Write((int)name.Kernel);
                writer.Write(name.Depth);
                writer.Write(name.Hash);
                writer.Write(name.Length);
                writer.Write(spots.Count);
                foreach (var spot in spots)
                {
                    writer.Write(spot.Text);
                    writer.Write((int)spot.Filling);
                    writer.Write(spot.Depth);
                    writer.Write((int)spot.Outer);
                    writer.Write((int)spot.Inner);
                    writer.Write(spot.IsOfKernel);
                    writer.Write(spot.Section);
                    writer.Write(spot.Step);
                    writer.Write(spot.Level);
                    writer.Write(spot.Field);
                    writer.Write(spot.Mask);
                    writer.Write(spot.Value);
                }
            }
        }

        var packed = new MemoryStream();
        using (var deflate = new DeflateStream(packed, CompressionLevel.Optimal)) deflate.Write(memory.ToArray());
        return packed.ToArray();
    }

    /// <summary>The bytes that are in the assembly, or none.</summary>
    public static byte[] Stored()
    {
        using var stream = typeof(Frames).Assembly.GetManifestResourceStream(Resource);
        if (stream is null) return [];
        var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    /// <summary>What bytes that <see cref="Write"/> wrote say, as they are before they are packed.</summary>
    public static byte[] Unpacked(byte[] packed)
    {
        var bytes = new MemoryStream();
        using (var deflate = new DeflateStream(new MemoryStream(packed), CompressionMode.Decompress)) deflate.CopyTo(bytes);
        return bytes.ToArray();
    }

    static IReadOnlyDictionary<Text, IReadOnlyList<ReadSpot>> Load()
    {
        var result = new Dictionary<Text, IReadOnlyList<ReadSpot>>();
        var packed = Stored();
        if (packed.Length == 0) return result;
        using var reader = new BinaryReader(new MemoryStream(Unpacked(packed)));
        for (var frames = reader.ReadInt32(); frames > 0; frames--)
        {
            var name = new Text((Role)reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt64(), reader.ReadInt32());
            var spots = new ReadSpot[reader.ReadInt32()];
            for (var i = 0; i < spots.Length; i++)
                spots[i] = new(
                    reader.ReadString(), (Filling)reader.ReadInt32(), reader.ReadInt32(), (Role)reader.ReadInt32(), (Role)reader.ReadInt32(), reader.ReadBoolean(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(),
                    reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt64());
            result[name] = spots;
        }

        return result;
    }
}
