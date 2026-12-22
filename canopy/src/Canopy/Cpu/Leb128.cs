using System.ComponentModel;

namespace Canopy.Cpu;

/// <summary>The shortest LEB128 form of a number, as a length and three words of bytes.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly record struct Leb128(int Length, int First, int Second, int Third)
{
    public static Leb128 Unsigned(ulong value)
    {
        Int128 bytes = 0;
        var length = 0;
        for (; value > 0x7F; value >>= 7) bytes |= (Int128)(value & 0x7F | 0x80) << (8 * length++);
        return Of(bytes | (Int128)value << (8 * length), length + 1);
    }

    public static Leb128 Signed(long value)
    {
        Int128 bytes = 0;
        var length = 0;
        for (; value is < -64 or > 63; value >>= 7) bytes |= (Int128)(value & 0x7F | 0x80) << (8 * length++);
        return Of(bytes | (Int128)(value & 0x7F) << (8 * length), length + 1);
    }

    static Leb128 Of(Int128 bytes, int length) => unchecked(new(length, (int)bytes, (int)(bytes >> 32), (int)(bytes >> 64)));
}
