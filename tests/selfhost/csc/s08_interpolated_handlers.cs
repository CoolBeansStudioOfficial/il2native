using System;
using System.Runtime.CompilerServices;
using System.Text;

[InterpolatedStringHandler]
ref struct LogHandler
{
    private readonly StringBuilder _sb;
    private readonly bool _enabled;
    public LogHandler(int literalLength, int formattedCount, bool enabled, out bool shouldAppend)
    {
        _enabled = enabled;
        shouldAppend = enabled;
        _sb = enabled ? new StringBuilder(literalLength) : null!;
    }
    public void AppendLiteral(string s) { if (_enabled) _sb.Append(s); }
    public void AppendFormatted<T>(T value) { if (_enabled) _sb.Append('<').Append(value).Append('>'); }
    public void AppendFormatted<T>(T value, string? format) where T : IFormattable { if (_enabled) _sb.Append(value.ToString(format, null)); }
    public void AppendFormatted(ReadOnlySpan<char> s, int alignment = 0) { if (_enabled) _sb.Append(s); }
    public override string ToString() => _enabled ? _sb.ToString() : "";
}

static class Program
{
    static string Log(bool enabled, [InterpolatedStringHandlerArgument("enabled")] ref LogHandler handler) => handler.ToString();

    static void Main()
    {
        int n = 42; double d = 3.14159; string s = "text";
        Console.WriteLine(Log(true, $"n={n} d={d:F2} s={s}"));
        Console.WriteLine(Log(false, $"never {n}").Length);
        Console.WriteLine($"{n,6}|{n,-6}|{d:0.0}|{s,8}");
        Console.WriteLine($"{(n > 10 ? "big" : "small")} {{literal}} {n:X}");
        var handler = new DefaultInterpolatedStringHandler(2, 2);
        handler.AppendLiteral("a=");
        handler.AppendFormatted(n);
        Console.WriteLine(handler.ToStringAndClear());
        string raw = $$"""
            {"n": {{n}}, "s": "{{s}}"}
            """;
        Console.WriteLine(raw);
        const string name = "const";
        const string combined = $"{name}-value";
        Console.WriteLine(combined);
        FormattableString f = $"{n} and {s}";
        Console.WriteLine(f.Format + "|" + f.ArgumentCount);
        Span<char> buffer = stackalloc char[32];
        buffer.TryWrite($"{n}-{s}", out int written);
        Console.WriteLine(buffer[..written].ToString());
    }
}
