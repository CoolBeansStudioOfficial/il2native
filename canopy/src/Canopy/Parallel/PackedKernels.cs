using System.Buffers.Text;
using System.Collections;
using System.ComponentModel;
using System.IO.Compression;
using System.Text;

namespace Canopy.Parallel;

/// <summary>
/// The kernels of a program for one back end. They repeat each other a lot and there are many, so an assembly has them packed,
/// and they are unpacked when a device first needs them. Once it has them, the texts may go.
/// </summary>
/// <param name="packed">Gives the texts, each ended by a zero, deflated and in base 64.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class PackedKernels(PackedKernels.Packed packed) : IReadOnlyList<string>
{
    public delegate ReadOnlySpan<byte> Packed();

    readonly WeakReference<string[]> unpacked = new([]);

    string[] Kernels
    {
        get
        {
            if (unpacked.TryGetTarget(out var known) && known.Length > 0) return known;
            unpacked.SetTarget(known = Unpack(packed()));
            return known;
        }
    }

    static string[] Unpack(ReadOnlySpan<byte> packed)
    {
        var bytes = new byte[Base64.GetMaxDecodedFromUtf8Length(packed.Length)];
        Base64.DecodeFromUtf8(packed, bytes, out _, out var size);
        using var inflated = new DeflateStream(new MemoryStream(bytes, 0, size), CompressionMode.Decompress);
        var text = new StreamReader(inflated, Encoding.UTF8).ReadToEnd();
        return text.Length == 0 ? [] : text[..^1].Split('\0');
    }

    public int Count => Kernels.Length;

    public string this[int index] => Kernels[index];

    public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)Kernels).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
