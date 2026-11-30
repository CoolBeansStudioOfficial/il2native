// A double formatted to UTF-8 bytes (Utf8Formatter, double.TryFormat on a byte span: what System.Text.Json writes): the shortest round-trip
// digits of values that need all 17, with a decimal point, an exponent and a sign.
using System;
using System.Buffers.Text;
using System.Text;

static class Program
{
    static string Utf8(double d)
    {
        Span<byte> b = stackalloc byte[64];
        Utf8Formatter.TryFormat(d, b, out int n);
        return Encoding.UTF8.GetString(b.Slice(0, n));
    }

    static string Utf8Span(double d, string? fmt)
    {
        Span<byte> b = stackalloc byte[64];
        d.TryFormat(b, out int n, fmt, System.Globalization.CultureInfo.InvariantCulture);
        return Encoding.UTF8.GetString(b.Slice(0, n));
    }

    static void Main()
    {
        double[] ds = { 1.5, 0.1 + 0.2, 1e21, -2.5e-3, 5e-324, 123456789.123456789, 0.30000000000000004, 100, 1e15, 1.7976931348623157e308, -0.0, 3.14159, 1.0 / 3 };
        foreach (var d in ds) Console.WriteLine(Utf8(d) + " " + Utf8Span(d, null) + " " + Utf8Span(d, "R") + " " + Utf8Span(d, "F3") + " " + Utf8Span(d, "E4") + " " + d.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        float[] fs = { 1.5f, 0.1f + 0.2f, 3.4028235e38f, 1e-7f };
        foreach (var f in fs)
        {
            Span<byte> b = stackalloc byte[64];
            Utf8Formatter.TryFormat(f, b, out int n);
            Console.WriteLine(Encoding.UTF8.GetString(b.Slice(0, n)));
        }
        Span<byte> m = stackalloc byte[64];
        Utf8Formatter.TryFormat(12345.6789m, m, out int mn);
        Console.WriteLine(Encoding.UTF8.GetString(m.Slice(0, mn)));
    }
}
