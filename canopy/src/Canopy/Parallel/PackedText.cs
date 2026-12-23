using System.Buffers.Text;
using System.ComponentModel;
using System.IO.Compression;
using System.Text;

namespace Canopy.Parallel;

/// <summary>Text that an assembly has packed, because plans and kernels repeat themselves a lot: deflated and in base 64.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PackedText
{
    public static string Pack(string text)
    {
        var packed = new MemoryStream();
        using (var deflated = new DeflateStream(packed, CompressionLevel.Optimal, leaveOpen: true)) deflated.Write(Encoding.UTF8.GetBytes(text));
        return Convert.ToBase64String(packed.GetBuffer(), 0, (int)packed.Length);
    }

    public static string Unpack(ReadOnlySpan<byte> packed)
    {
        var bytes = new byte[Base64.GetMaxDecodedFromUtf8Length(packed.Length)];
        Base64.DecodeFromUtf8(packed, bytes, out _, out var size);
        using var inflated = new DeflateStream(new MemoryStream(bytes, 0, size), CompressionMode.Decompress);
        return new StreamReader(inflated, Encoding.UTF8).ReadToEnd();
    }
}
