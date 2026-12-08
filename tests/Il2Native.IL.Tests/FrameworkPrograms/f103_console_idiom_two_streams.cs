// console text: on (the proof holds: Console.Out and Console.Error take the non-throwing UTF-8 of Encoding.Default, so they
// are the platform's text writer, Upstream/System.Console/Boundary/EngineConsole.cs, which gives the bytes the stock writer would)
// expect: e|😀|\n�|\n�ab\n
// Console.Out and Console.Error are two writers with an encoder of their own each (the oracle's would be one): a high
// surrogate held by Out is not touched by what Error writes, and the pair is whole when Out's low one comes. The
// expected text is what .NET's two writers give; the host's one console shows them in the order written.
using System;

static class Program
{
    static void Main()
    {
        Console.Write('\uD83D');          // held by Out
        Console.Error.Write("e|");        // Error's own state
        Console.Write('\uDE00');          // the pair is whole: written now
        Console.Write("|\n");
        Console.Error.Write('\uDE00');    // a lone low surrogate on Error: U+FFFD
        Console.Error.Write("|\n");
        Console.Error.Write('\uD83D');    // held by Error ...
        Console.Out.Flush();              // ... Out's flush does not end it
        Console.Error.Write("ab\n");      // ... so a high surrogate before text: U+FFFD
    }
}
