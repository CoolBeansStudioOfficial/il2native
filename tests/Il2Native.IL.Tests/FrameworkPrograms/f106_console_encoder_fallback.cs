// idiom: off
// console text: off
// expect: a?b\nplain é\n
// A program that sets an EncoderFallback (on a clone of Encoding.UTF8, which it makes the console's encoding) takes the
// stock path: the fallback is not the stock UTF-8's U+FFFD, and the console writes what the program's fallback says.
using System;
using System.Text;

static class Program
{
    static void Main()
    {
        var e = (Encoding)Encoding.UTF8.Clone();
        e.EncoderFallback = new EncoderReplacementFallback("?");
        Console.OutputEncoding = e;
        Console.Write("a\uD800b\n");
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.WriteLine("plain é");
    }
}
