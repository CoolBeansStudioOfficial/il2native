namespace Canopy.Compiler.Rules;

/// <summary>All frames, read once.</summary>
static class Frames
{
    /// <summary>The methods of the CPU are in a class, which is in a namespace or not.</summary>
    const int Deepest = 3;

    static readonly IReadOnlyList<Lazy<IReadOnlyList<ReadSpot>>> cpu = [.. Enumerable.Range(0, Deepest + 1).SelectMany(depth => Enum.GetValues<Role>().Select(role => new Lazy<IReadOnlyList<ReadSpot>>(() => FrameReader.Read(role, CpuFrames.Of(role), depth))))];

    /// <summary>The most that says which of several frames of the same kind a kernel needs.</summary>
    public const int Variants = 16;

    static readonly IReadOnlyList<Lazy<IReadOnlyList<ReadSpot>>> cuda = [.. Enumerable.Range(0, Variants).SelectMany(variant => Enum.GetValues<Role>().Select(role => new Lazy<IReadOnlyList<ReadSpot>>(() => FrameReader.Read(role, CudaFrames.Of(role, variant), 0))))];

    static readonly IReadOnlyList<Lazy<IReadOnlyList<ReadSpot>>> webGpu = [.. Enumerable.Range(0, 2).SelectMany(variant => Enum.GetValues<Role>().Select(role => new Lazy<IReadOnlyList<ReadSpot>>(() => FrameReader.Read(role, WgslFrames.Of(role, variant), 0))))];

    public static IReadOnlyList<ReadSpot> WebGpu(Role role, int variant) => webGpu[variant * (webGpu.Count / 2) + (int)role].Value;

    public static IReadOnlyList<ReadSpot> Cuda(Role role, int variant) => cuda[variant * (cuda.Count / Variants) + (int)role].Value;

    public static IReadOnlyList<ReadSpot> Cpu(Role role, int depth) => cpu[depth * (cpu.Count / (Deepest + 1)) + (int)role].Value;
}
