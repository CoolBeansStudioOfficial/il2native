// A lazily filled cache passed by ref to a field (NumberFormatInfo's GetUtf8Span: `GetUtf8Span(ref _numberDecimalSeparatorUtf8, _numberDecimalSeparator)`): each of
// many reference fields of one object has its own cache, filled through a ref to it, with a span made over the array.
using System;
using System.Runtime.InteropServices;
using System.Text;

sealed class Info
{
    string _neg = "-", _pos = "+", _dec = ".", _grp = ",", _nan = "NaN";
    byte[]? _negUtf8, _posUtf8, _decUtf8, _grpUtf8, _nanUtf8;

    static byte[] Create(ref byte[]? cache, string value)
    {
        byte[] b = new byte[Encoding.UTF8.GetByteCount(value) + 1];
        Encoding.UTF8.GetBytes(value.AsSpan(), b);
        cache = b;
        return b;
    }

    static ReadOnlySpan<byte> Get(ref byte[]? cache, string value)
    {
        byte[]? c = cache;
        c ??= Create(ref cache, value);
        return MemoryMarshal.CreateReadOnlySpan(ref MemoryMarshal.GetArrayDataReference(c), c.Length - 1);
    }

    public string Neg() => Encoding.UTF8.GetString(Get(ref _negUtf8, _neg));
    public string Pos() => Encoding.UTF8.GetString(Get(ref _posUtf8, _pos));
    public string Dec() => Encoding.UTF8.GetString(Get(ref _decUtf8, _dec));
    public string Grp() => Encoding.UTF8.GetString(Get(ref _grpUtf8, _grp));
    public string Nan() => Encoding.UTF8.GetString(Get(ref _nanUtf8, _nan));
}

static class Program
{
    static void Main()
    {
        var i = new Info();
        Console.WriteLine(i.Neg() + i.Dec() + i.Pos() + i.Grp() + i.Nan());
        Console.WriteLine(i.Dec() + i.Neg() + i.Nan() + i.Pos() + i.Grp());
        Console.WriteLine(i.Nan() + i.Grp() + i.Dec() + i.Neg() + i.Pos());
        var j = new Info();
        Console.WriteLine(j.Dec() + j.Pos() + j.Dec() + j.Neg());
    }
}
