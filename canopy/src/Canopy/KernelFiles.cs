using System.Security.Cryptography;

namespace Canopy;

/// <summary>
/// The files in which translated kernels are kept from one start to the next. Several processes may use the same folder. A file has
/// the hash of what it is known by for a name, and begins with that of its content.
/// </summary>
static class KernelFiles
{
    public static string NameOf(ReadOnlySpan<byte> key) => Convert.ToHexString(SHA256.HashData(key));

    /// <summary>What a file keeps, or null if there is none or it cannot be read or trusted.</summary>
    public static byte[]? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var all = File.ReadAllBytes(path);
            return all.Length > SHA256.HashSizeInBytes && SHA256.HashData(all.AsSpan(SHA256.HashSizeInBytes)).AsSpan().SequenceEqual(all.AsSpan(0, SHA256.HashSizeInBytes))
                ? all[SHA256.HashSizeInBytes..] : null;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Keeps something. If it cannot be written, the next start makes it again.</summary>
    public static void Write(string path, ReadOnlySpan<byte> content)
    {
        try
        {
            // Whoever reads at the same time finds the whole file or none.
            var written = $"{path}.{Guid.NewGuid():N}";
            using (var file = File.Create(written))
            {
                file.Write(SHA256.HashData(content));
                file.Write(content);
            }

            File.Move(written, path, overwrite: true);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
        }
    }
}
