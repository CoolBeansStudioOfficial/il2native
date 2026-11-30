using System;

ref struct Cursor
{
    private readonly Span<int> _data;
    private int _pos;
    public Cursor(Span<int> data) { _data = data; _pos = 0; }
    public bool Next(out int value)
    {
        if (_pos < _data.Length) { value = _data[_pos++]; return true; }
        value = 0;
        return false;
    }
    public ref int Current => ref _data[_pos - 1];
}

ref struct Window
{
    public ReadOnlySpan<char> Text;
    public ref int Count;
    public Window(ReadOnlySpan<char> text, ref int count) { Text = text; Count = ref count; }
}

static class Program
{
    static int Sum(scoped ReadOnlySpan<int> values)
    {
        int total = 0;
        foreach (var v in values) total += v;
        return total;
    }

    static ref readonly int Max(in int a, in int b) => ref (a >= b ? ref a : ref b);

    static void Main()
    {
        Span<int> buffer = stackalloc int[8];
        for (int i = 0; i < buffer.Length; i++) buffer[i] = i * 3;
        var cursor = new Cursor(buffer);
        while (cursor.Next(out var v))
        {
            if (v % 2 == 0) cursor.Current = -v;
        }
        Console.WriteLine(Sum(buffer));
        Console.WriteLine(Sum(buffer[2..5]));
        int x = 4, y = 9;
        Console.WriteLine(Max(in x, in y));
        int count = 0;
        var window = new Window("hello world".AsSpan(), ref count);
        foreach (var c in window.Text) if (c == 'o') window.Count++;
        Console.WriteLine(count);
        ReadOnlySpan<byte> utf8 = "text"u8;
        Console.WriteLine(utf8.Length);
        var parts = "a,b,c".AsSpan();
        int commas = 0;
        foreach (var r in parts.Split(',')) commas++;
        Console.WriteLine(commas);
    }
}
