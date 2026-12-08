#nullable enable
using System;
using System.Buffers.Binary;
using System.Text;

namespace Il2Native.IL.Cache;

/// <summary>A cache entry that cannot be read: truncated, malformed, or naming an entity this compile does not have
/// (another build of an input). The caller treats the entry as a miss; a store never trusts one.</summary>
public sealed class CacheFormatException(string message) : Exception(message);

/// <summary>A value the cache cannot represent (a compiler-made entity with no stable form, an object lowering made
/// that no symbol names): the computation is not cached. Not an error.</summary>
public sealed class CacheUnsupportedException(string message) : Exception(message);

/// <summary>IL2NATIVE_CACHE=verify found a stored or encoded import that differs from a fresh one: a cache bug. It fails the
/// compile: an import's error handler (IlCompiler.ImportMethod, which turns other exceptions into the method's error) lets it
/// through, so that it is never taken for the method's own failure (the cache job's f546: swallowed, the reach changed).</summary>
public sealed class CacheVerifyException(string message) : InvalidOperationException(message);

/// <summary>Reads what <see cref="CacheWriter"/> wrote, in the same order; anything malformed throws
/// <see cref="CacheFormatException"/>.</summary>
public ref struct CacheReader
{
    readonly ReadOnlySpan<byte> _data;
    int _pos;

    public CacheReader(ReadOnlySpan<byte> data) { _data = data; _pos = 0; }

    public readonly int Position => _pos;
    public readonly int Remaining => _data.Length - _pos;
    public readonly bool AtEnd => _pos == _data.Length;
    /// <summary>Fails unless every byte was read (an entry with trailing bytes is malformed).</summary>
    public readonly void ExpectEnd() { if (!AtEnd) throw new CacheFormatException($"{Remaining} bytes left after the entry"); }

    ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || n > _data.Length - _pos) throw new CacheFormatException($"entry truncated (wanted {n} bytes at {_pos}, {Remaining} left)");
        var s = _data.Slice(_pos, n);
        _pos += n;
        return s;
    }

    public byte Byte()
    {
        if (_pos >= _data.Length) throw new CacheFormatException($"entry truncated at {_pos}");
        return _data[_pos++];
    }
    public bool Bool() => Byte() switch { 0 => false, 1 => true, var b => throw new CacheFormatException($"bad bool {b} at {_pos - 1}") };

    public ulong U64()
    {
        ulong v = 0; int shift = 0;
        while (true)
        {
            byte b = Byte();
            if (shift == 63 && b > 1) throw new CacheFormatException($"LEB128 overflow at {_pos - 1}");
            v |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return v;
            shift += 7;
            if (shift > 63) throw new CacheFormatException($"LEB128 too long at {_pos - 1}");
        }
    }
    public uint U32() { var v = U64(); if (v > uint.MaxValue) throw new CacheFormatException($"u32 out of range: {v}"); return (uint)v; }
    public int Count() { var v = U64(); if (v > int.MaxValue) throw new CacheFormatException($"count out of range: {v}"); return (int)v; }
    /// <summary>A count of items each at least <paramref name="minBytes"/> long: one larger than what is left is malformed
    /// (so a bad count never makes a huge allocation).</summary>
    public int Count(int minBytes) { int n = Count(); if (minBytes > 0 && (long)n * minBytes > Remaining) throw new CacheFormatException($"count {n} exceeds the entry"); return n; }

    public long S64()
    {
        long v = 0; int shift = 0; byte b;
        do
        {
            if (shift > 63) throw new CacheFormatException($"SLEB128 too long at {_pos}");
            b = Byte();
            v |= (long)(b & 0x7F) << shift;
            shift += 7;
        } while ((b & 0x80) != 0);
        if (shift < 64 && (b & 0x40) != 0) v |= -1L << shift;
        return v;
    }
    public int S32() { var v = S64(); if (v is < int.MinValue or > int.MaxValue) throw new CacheFormatException($"s32 out of range: {v}"); return (int)v; }

    public uint Fixed32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public ulong Fixed64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));
    public Guid Guid() => new(Take(16));

    public string? String()
    {
        var n = U64();
        if (n == 0) return null;
        if (n - 1 > (ulong)Remaining) throw new CacheFormatException($"string of {n - 1} bytes exceeds the entry");
        return Encoding.UTF8.GetString(Take((int)(n - 1)));
    }
    public string StringNotNull() => String() ?? throw new CacheFormatException($"null string at {_pos}");

    public ReadOnlySpan<byte> Bytes() => Take(Count());
    public ReadOnlySpan<byte> Raw(int n) => Take(n);
}
