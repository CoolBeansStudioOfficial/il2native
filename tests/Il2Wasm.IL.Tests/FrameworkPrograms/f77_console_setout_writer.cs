// idiom: any (on when the proof holds: docs/SIZE-HELLO.md section 8)
// expect: wrapped: False\nvia a writer é 😀\nsame again\nback\n
// Console.SetOut with a writer of the program's own (a StreamWriter over the standard output stream, of the default UTF-8):
// Console.Out is the program's writer wrapped for synchronization, never the writer itself (its identity as in .NET), what
// is written goes out through the program's writer, and the console's own writer is still the one SetOut was given back.
using System;
using System.IO;
using System.Text;

static class Program
{
    static void Main()
    {
        var console = Console.Out;
        var mine = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
        Console.SetOut(mine);
        Console.WriteLine("wrapped: " + ReferenceEquals(Console.Out, mine));
        Console.WriteLine("via a writer é \U0001F600");
        Console.SetOut(Console.Out);
        Console.WriteLine("same again");
        Console.SetOut(console);
        Console.WriteLine("back");
    }
}
