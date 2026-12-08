#nullable enable
using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

// (the cache's codecs work on the back end's internal types, WasmFunction and its instructions; the cache tests check
// them directly, as the back end's own tests do)
[assembly: InternalsVisibleTo("Il2Native.IL.Tests")]

namespace Il2Native.IL.Cache;

/// <summary>Appends the bytes of one cache entry (docs/design/SHIFT-1.md 4.1): unsigned and signed LEB128, fixed-width
/// little-endian words, UTF-8 strings and raw spans. Every encoding has exactly one form, so equal values give equal
/// bytes (verify mode compares serialized forms). Passed by ref; the buffer grows by doubling.</summary>
public ref struct CacheWriter
{
    byte[] _buf;
    int _len;

    public CacheWriter(int capacity) { _buf = new byte[Math.Max(16, capacity)]; _len = 0; }

    /// <summary>The bytes written so far.</summary>
    public readonly ReadOnlySpan<byte> Written => _buf == null ? default : _buf.AsSpan(0, _len);
    public readonly int Length => _len;
    public readonly byte[] ToArray() => Written.ToArray();
    /// <summary>Forgets what was written, keeping the buffer.</summary>
    public void Clear() => _len = 0;

    Span<byte> Grow(int n)
    {
        _buf ??= new byte[Math.Max(64, n)];
        if (_len + n > _buf.Length) Array.Resize(ref _buf, Math.Max(_buf.Length * 2, _len + n));
        var s = _buf.AsSpan(_len, n);
        _len += n;
        return s;
    }

    public void Byte(byte b) { if (_buf != null && _len < _buf.Length) _buf[_len++] = b; else Grow(1)[0] = b; }
    public void Bool(bool b) => Byte(b ? (byte)1 : (byte)0);

    /// <summary>Unsigned LEB128.</summary>
    public void U64(ulong v)
    {
        while (v >= 0x80) { Byte((byte)(v | 0x80)); v >>= 7; }
        Byte((byte)v);
    }
    public void U32(uint v) => U64(v);
    /// <summary>A non-negative count or index (unsigned LEB128); a negative one is a codec bug.</summary>
    public void Count(int v)
    {
        if (v < 0) throw new ArgumentOutOfRangeException(nameof(v), v, "a count is never negative");
        U64((ulong)v);
    }

    /// <summary>Signed LEB128 (zigzag-free, as wasm writes it).</summary>
    public void S64(long v)
    {
        while (true)
        {
            byte x = (byte)(v & 0x7F); v >>= 7;
            bool done = v == 0 && (x & 0x40) == 0 || v == -1 && (x & 0x40) != 0;
            if (!done) x |= 0x80;
            Byte(x);
            if (done) return;
        }
    }
    public void S32(int v) => S64(v);

    public void Fixed32(uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Grow(4), v);
    public void Fixed64(ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(Grow(8), v);
    public void Guid(Guid g) { if (!g.TryWriteBytes(Grow(16))) throw new InvalidOperationException(); }

    /// <summary>A string: its UTF-8 length + 1 (0: null), then the bytes.</summary>
    public void String(string? s)
    {
        if (s == null) { Byte(0); return; }
        int n = Encoding.UTF8.GetByteCount(s);
        U64((ulong)n + 1);
        Encoding.UTF8.GetBytes(s, Grow(n));
    }

    /// <summary>A span with its length first.</summary>
    public void Bytes(ReadOnlySpan<byte> b) { Count(b.Length); Raw(b); }
    /// <summary>A span without its length (the reader must know it).</summary>
    public void Raw(ReadOnlySpan<byte> b) => b.CopyTo(Grow(b.Length));
}
