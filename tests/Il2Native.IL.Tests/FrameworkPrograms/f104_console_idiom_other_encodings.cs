// idiom: off
// console text: off
// oracle: utf8-stream
// A program with a StreamWriter of another encoding (UTF-8 that throws on a lone surrogate, UTF-16, Latin-1) takes the
// stock path, for the console's writers too: the exact type of a writer's encoding is not the stock UTF-8's alone. Every
// behaviour is the stock one: the exception, its text, the bytes before it, the replacement of Latin-1, the byte order
// mark of UTF-16, and the console's own text and surrogates.
using System;
using System.IO;
using System.Text;

static class Program
{
    static void Main()
    {
        var ms = new MemoryStream();
        var strict = new StreamWriter(ms, new UTF8Encoding(false, true));
        strict.Write("ok"); strict.Flush();
        strict.Write("a\uD800b");
        try { strict.Flush(); } catch (EncoderFallbackException e) { Console.WriteLine(e.GetType().Name + ": " + e.Message); }
        Console.WriteLine(BitConverter.ToString(ms.ToArray()));

        var u = new MemoryStream();
        using (var w = new StreamWriter(u, Encoding.Unicode)) w.Write("hé😀");
        Console.WriteLine(BitConverter.ToString(u.ToArray()));

        var l = new MemoryStream();
        using (var w = new StreamWriter(l, Encoding.Latin1)) w.Write("hé€😀z");
        Console.WriteLine(BitConverter.ToString(l.ToArray()));

        Console.WriteLine("café € \U0001F600 end");
        Console.Write('\uD83D'); Console.Write('\uDE00'); Console.WriteLine("|pair");
        Console.Write('\uD83D'); Console.Out.Flush(); Console.Write('\uDE00'); Console.WriteLine("|flush between");
        Console.Write('\uDE00'); Console.Write('\uD83D'); Console.Write('a'); Console.WriteLine("|lone low, high, a");
        Console.Error.WriteLine("on error é");
        var sb = new StringBuilder();
        for (int i = 0; i < 700; i++) sb.Append(i % 5 == 0 ? 'é' : (char)('a' + i % 26));
        Console.WriteLine(sb.ToString());
    }
}
