using System.IO.Compression;

namespace Canopy.Cuda;

/// <summary>
/// The kernels of the library's commands as PTX. They are written when Canopy is built (section 3.5 of CANOPY.md), by
/// <c>Canopy.Kernels</c>, and lie in this assembly. The devices' limits need two variants of what prepares the kernels.
/// </summary>
static class CudaBuilt
{
    public const string Name = "cuda-kernels";

    /// <summary>What a session translates, as C# writes its text: the preparations for its kind of driver, then the commands.</summary>
    public static IReadOnlyList<string> Sources(bool leavesOut) => [.. CudaPreparing.All(leavesOut), .. CudaCommands.All];

    /// <summary>The PTX of each, for drivers that cannot leave kernels out and for those that can.</summary>
    public static void Write(Stream to)
    {
        using var writer = new BinaryWriter(new BrotliStream(to, CompressionLevel.SmallestSize, true));
        foreach (var leavesOut in (bool[])[false, true])
        {
            var written = Sources(leavesOut).AsParallel().AsOrdered().Select(PtxWriter.Write).ToList();
            writer.Write(written.Count);
            foreach (var text in written) writer.Write(text);
        }
    }

    /// <summary>The PTX of <see cref="Sources"/>, in the same order.</summary>
    public static IReadOnlyList<string> Read(bool leavesOut)
    {
        using var reader = new BinaryReader(new BrotliStream(typeof(CudaBuilt).Assembly.GetManifestResourceStream(Name)!, CompressionMode.Decompress));
        while (true)
        {
            var texts = new string[reader.ReadInt32()];
            for (var i = 0; i < texts.Length; i++) texts[i] = reader.ReadString();
            if (!leavesOut) return texts;
            leavesOut = false;
        }
    }
}
