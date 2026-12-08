// console text: on (the proof holds: Console.Out and Console.Error take the non-throwing UTF-8 of Encoding.Default, so they
// are the platform's text writer, Upstream/System.Console/Boundary/EngineConsole.cs, which gives the bytes the stock writer would)
// oracle: utf8-stream
// The console text rule (Lower/ConsoleIdiom.cs): Console.Out and Console.Error, over the stock UTF-8 encoding, write
// their text to the platform as the stock StreamWriter's bytes would give it. The output
// bytes are .NET's: text beyond ASCII (2, 3 and 4 byte sequences), lines past the writer's 256-char buffer with a
// multi-byte char or a surrogate pair on its edge, numbers, and the two streams in order (the oracle's own Console.Out
// and Console.Error are one StreamWriter over a stream, as the host's two are one console).
using System;
using System.Text;

static class Program
{
    static void Main()
    {
        Console.WriteLine("plain ascii");
        Console.Write('x'); Console.Write("yz"); Console.WriteLine();
        Console.WriteLine(42); Console.WriteLine(-7L); Console.WriteLine(3.5); Console.WriteLine(true);
        Console.Error.WriteLine("on error");
        Console.WriteLine("café € 中文 \U0001F600 end");

        var sb = new StringBuilder();
        for (int i = 0; i < 700; i++) sb.Append(i % 5 == 0 ? 'é' : i % 7 == 0 ? '€' : (char)('a' + i % 26));
        Console.WriteLine(sb.ToString());
        Console.Error.WriteLine(sb.ToString());

        // a pair, and a 3-byte char, at each place around the buffer's edge
        for (int pad = 250; pad <= 260; pad++)
        {
            Console.WriteLine(new string('p', pad) + "\U0001F600" + "|");
            Console.WriteLine(new string('q', pad) + "€" + "|");
        }

        Console.Out.Write(new char[] { 'a', 'b', 'c' }, 1, 2);
        Console.Out.Flush();
        Console.Error.Write("e1"); Console.Out.Write("o1"); Console.Error.Write("e2"); Console.Out.WriteLine("o2");
        Console.WriteLine("{0}-{1}", 1, "two");
        Console.Out.WriteLine(new ReadOnlySpan<char>(new[] { 's', 'p', 'a', 'n' }));
        Console.Out.Write("a\nb\r\nc");
        Console.Out.WriteLine();
        // (the writer's encoding, made the first time it is read: UTF-8 without a preamble, the same object each time)
        var enc = Console.Out.Encoding;
        Console.WriteLine(enc.WebName + " " + enc.GetPreamble().Length + " " + ReferenceEquals(enc, Console.Out.Encoding) + " " + ReferenceEquals(Console.Error.Encoding, Console.Error.Encoding));
    }
}
