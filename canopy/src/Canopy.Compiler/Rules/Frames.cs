using System.Collections.Concurrent;
using Canopy.Compiler.Division;

namespace Canopy.Compiler.Rules;

/// <summary>Which frame a kernel needs.</summary>
/// <param name="Which">For the CPU how deep its methods are in blocks, and for graphics cards which of several frames of the same kind it is.</param>
readonly record struct FrameKey(Target Target, Role Kernel, int Which);

/// <summary>All frames. Each is read once.</summary>
static class Frames
{
    static readonly ConcurrentDictionary<FrameKey, IReadOnlyList<ReadSpot>> read = new();

    static FrameReader.Asked TextOf(FrameKey key) => key.Target switch
    {
        Target.Cpu => new(key.Kernel, CpuFrames.Of(key.Kernel), key.Which),
        Target.Cuda => new(key.Kernel, CudaFrames.Of(key.Kernel, key.Which), 0),
        _ => new(key.Kernel, WgslFrames.Of(key.Kernel, key.Which), 0),
    };

    /// <summary>Reads some frames together, but for those that were read before.</summary>
    public static void Read(IEnumerable<FrameKey> frames)
    {
        List<FrameKey> missing = [.. frames.Distinct().Where(k => !read.ContainsKey(k))];
        if (missing.Count == 0) return;
        foreach (var (key, spots) in missing.Zip(FrameReader.Read(missing.ConvertAll(TextOf)))) read.TryAdd(key, spots);
    }

    public static IReadOnlyList<ReadSpot> Of(FrameKey key) => read[key];
}
