// NumberFormatInfo's accessors for a format over a character type: `ReadOnlySpan<TChar> DecTChar<TChar>()` returns a span over the cached UTF-8 bytes
// (through a forwarding BitCast) or over the string's chars, and a generic formatter keeps several of them at once.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

sealed class Info
{
    string _neg = "-", _pos = "+", _dec = ".", _grp = ",";
    byte[]? _negUtf8, _posUtf8, _decUtf8, _grpUtf8;

    static ReadOnlySpan<byte> GetUtf8Span(ref byte[]? cache, string value)
    {
        byte[]? c = cache;
        if (c == null)
        {
            c = new byte[Encoding.UTF8.GetByteCount(value) + 1];
            Encoding.UTF8.GetBytes(value.AsSpan(), c);
            cache = c;
        }
        return MemoryMarshal.CreateReadOnlySpan(ref MemoryMarshal.GetArrayDataReference(c), c.Length - 1);
    }

    public ReadOnlySpan<TChar> Neg<TChar>() where TChar : unmanaged =>
        typeof(TChar) == typeof(char) ? Unsafe.BitCast<ReadOnlySpan<char>, ReadOnlySpan<TChar>>(_neg.AsSpan()) : Unsafe.BitCast<ReadOnlySpan<byte>, ReadOnlySpan<TChar>>(GetUtf8Span(ref _negUtf8, _neg));
    public ReadOnlySpan<TChar> Pos<TChar>() where TChar : unmanaged =>
        typeof(TChar) == typeof(char) ? Unsafe.BitCast<ReadOnlySpan<char>, ReadOnlySpan<TChar>>(_pos.AsSpan()) : Unsafe.BitCast<ReadOnlySpan<byte>, ReadOnlySpan<TChar>>(GetUtf8Span(ref _posUtf8, _pos));
    public ReadOnlySpan<TChar> Dec<TChar>() where TChar : unmanaged =>
        typeof(TChar) == typeof(char) ? Unsafe.BitCast<ReadOnlySpan<char>, ReadOnlySpan<TChar>>(_dec.AsSpan()) : Unsafe.BitCast<ReadOnlySpan<byte>, ReadOnlySpan<TChar>>(GetUtf8Span(ref _decUtf8, _dec));
    public ReadOnlySpan<TChar> Grp<TChar>() where TChar : unmanaged =>
        typeof(TChar) == typeof(char) ? Unsafe.BitCast<ReadOnlySpan<char>, ReadOnlySpan<TChar>>(_grp.AsSpan()) : Unsafe.BitCast<ReadOnlySpan<byte>, ReadOnlySpan<TChar>>(GetUtf8Span(ref _grpUtf8, _grp));
}

static class Program
{
    static string Join<TChar>(Info i, int mode) where TChar : unmanaged
    {
        // (several spans alive at once, each taken from a call)
        var sb = new StringBuilder();
        ReadOnlySpan<TChar> d = i.Dec<TChar>();
        ReadOnlySpan<TChar> n = i.Neg<TChar>();
        if (mode > 0) { ReadOnlySpan<TChar> p = i.Pos<TChar>(); Append(sb, p); }
        Append(sb, n);
        Append(sb, d);
        if (mode > 1) Append(sb, i.Grp<TChar>());
        Append(sb, i.Dec<TChar>());
        return sb.ToString();
    }

    static void Append<TChar>(StringBuilder sb, ReadOnlySpan<TChar> s) where TChar : unmanaged
    {
        if (typeof(TChar) == typeof(char)) sb.Append(Unsafe.BitCast<ReadOnlySpan<TChar>, ReadOnlySpan<char>>(s));
        else sb.Append(Encoding.UTF8.GetString(Unsafe.BitCast<ReadOnlySpan<TChar>, ReadOnlySpan<byte>>(s)));
    }

    static void Main()
    {
        var i = new Info();
        for (int round = 0; round < 3; round++)
            for (int mode = 0; mode < 3; mode++)
                Console.WriteLine(Join<byte>(i, mode) + " " + Join<char>(i, mode));
        var j = new Info();
        Console.WriteLine(Join<byte>(j, 2) + Join<byte>(j, 0));
    }
}
