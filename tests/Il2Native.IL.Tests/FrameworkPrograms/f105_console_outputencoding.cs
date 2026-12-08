// idiom: off
// console text: off
// expect: before é\nafter é\nxcaught EncoderFallbackException\nrecovered é\n
// Console.OutputEncoding changed: the console's writer is made again over the new encoding, and the program takes the
// stock path (a writer's encoding is of more than one type). A UTF-8 that throws on a lone surrogate throws from
// Console.Write; the encoding set again, the console writes again.
// IL2NATIVE_CONSOLE_IDIOM_BREAK=1 and IL2NATIVE_CONSOLE_TEXT_BREAK=1 (the proof that no UTF-8 throws skipped) apply the rules
// here, where the throwing UTF-8 is written with.
using System;
using System.Text;

static class Program
{
    static void Main()
    {
        Console.WriteLine("before é");
        Console.OutputEncoding = new UTF8Encoding(false, true);
        Console.WriteLine("after é");
        try { Console.Write('\uD800'); Console.Write('x'); }
        catch (EncoderFallbackException e) { Console.OutputEncoding = new UTF8Encoding(false); Console.WriteLine("caught " + e.GetType().Name); }
        Console.WriteLine("recovered é");
    }
}
