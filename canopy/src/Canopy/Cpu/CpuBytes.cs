using System.ComponentModel;
using System.Numerics;

namespace Canopy.Cpu;

/// <summary>Bytes that one kernel writes, one after another.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class CpuBytes
{
    byte[] bytes = new byte[256];

    internal int Count { get; private set; }

    internal ReadOnlySpan<byte> Written => bytes.AsSpan(0, Count);

    Span<byte> Room(int size)
    {
        if (Count + size > bytes.Length) Array.Resize(ref bytes, Math.Max(checked(Count + size), checked(2 * bytes.Length)));
        var room = bytes.AsSpan(Count, size);
        Count += size;
        return room;
    }

    /// <summary>The low bytes of a number, the lowest first.</summary>
    public void Fixed(ulong value, int size)
    {
        var room = Room(size);
        for (var i = 0; i < room.Length; i++, value >>= 8) room[i] = (byte)value;
    }

    /// <summary>The shortest unsigned LEB128 form.</summary>
    public void Unsigned(ulong value)
    {
        var room = Room((70 - BitOperations.LeadingZeroCount(value | 1)) / 7);
        for (var i = 0; i < room.Length; i++, value >>= 7) room[i] = (byte)(i == room.Length - 1 ? value : value | 0x80);
    }

    /// <summary>The shortest signed LEB128 form.</summary>
    public void Signed(long value)
    {
        var room = Room((64 - BitOperations.LeadingZeroCount((ulong)(value ^ (value >> 63)))) / 7 + 1);
        for (var i = 0; i < room.Length; i++, value >>= 7) room[i] = (byte)(i == room.Length - 1 ? value & 0x7F : value | 0x80);
    }

    public void Range(byte[] input, int start, int count) => input.AsSpan(start, count).CopyTo(Room(count));
}
