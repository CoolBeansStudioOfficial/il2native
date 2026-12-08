// console text: on (the proof holds: Console.Out and Console.Error take the non-throwing UTF-8 of Encoding.Default, so they
// are the platform's text writer, Upstream/System.Console/Boundary/EngineConsole.cs, which gives the bytes the stock writer would)
// oracle: utf8-stream
// Surrogates through the console's text writer (the console text rule, Lower/ConsoleIdiom.cs): a pair written whole, a pair split across
// Write calls (the encoder holds the high surrogate between the flushes AutoFlush makes), a lone one, the held one lost
// to an explicit Flush() (which ends the encoder's state: the next low surrogate is alone), and a long run of them past
// the 256-char buffer. The oracle writes through .NET's own StreamWriter over a stream, so the bytes are the stock encoder's.
using System;
using System.Text;

static class Program
{
    static void Main()
    {
        Console.Write('\uD83D'); Console.Write('\uDE00'); Console.WriteLine("|whole pair by chars");
        Console.Write("\uD83D"); Console.Write("\uDE00x"); Console.WriteLine("|split across strings");
        Console.Write("ab\uD83D"); Console.Write("\uDE00cd"); Console.WriteLine("|split after text");
        Console.Write('\uD83D'); Console.Out.Flush(); Console.Write('\uDE00'); Console.WriteLine("|flush between");
        Console.Write('\uDE00'); Console.WriteLine("|lone low");
        Console.Write('\uD83D'); Console.Write('a'); Console.WriteLine("|high then a");
        Console.Write('\uD83D'); Console.Write('\uD83D'); Console.Write('\uDE00'); Console.WriteLine("|high high low");
        Console.Write("\uD83D\uD83D"); Console.Out.Flush(); Console.WriteLine("|two highs flushed");
        Console.Write("ab\uD83D"); Console.WriteLine("|high before newline");
        Console.Write('\uD83D'); Console.Out.Flush(); Console.Out.Flush(); Console.WriteLine("|flushed twice");
        Console.Write("tail\uD800"); Console.Out.Flush(); Console.WriteLine("|end");
        Console.Write('\uDBFF'); Console.Write('\uDFFF'); Console.WriteLine("|max pair");
        Console.Write('\uD800'); Console.Write('\uDC00'); Console.WriteLine("|min pair");
        Console.Write("퟿￿"); Console.WriteLine("|edges of the BMP");

        // a run of pairs, and of lone ones, past the buffer, in chunks that cut pairs at many places
        var sb = new StringBuilder();
        for (int i = 0; i < 400; i++) { sb.Append('\uD83D'); sb.Append(i % 3 == 0 ? '\uDE00' : 'x'); }
        string run = sb.ToString();
        for (int cut = 1; cut < 9; cut++)
        {
            for (int at = 0; at < run.Length; at += cut) Console.Write(run.Substring(at, Math.Min(cut, run.Length - at)));
            Console.WriteLine("|cut " + cut);
        }
        Console.Out.Write(run.ToCharArray(), 0, run.Length - 1);
        Console.Out.Write(run[run.Length - 1]);
        Console.WriteLine("|chars");
        Console.Error.Write('\uD83D'); Console.Error.Write('\uDE00'); Console.Error.WriteLine("|on error");
    }
}
