// Console output's UTF-8 goes to the host as it is (Platform.WriteUtf8, the write_utf8 import) and the host decodes it:
// a line longer than StreamWriter's buffer (several writes), an empty write, single characters, numbers. (Text beyond
// ASCII is not compared here: the in-process oracle's output loses it on this harness; il2native's own output of it was
// checked by hand when write_utf8 came in.)
using System;
using System.Text;

static class Program
{
    static void Main()
    {
        Console.WriteLine("ascii line");
        Console.Write("");
        var sb = new StringBuilder();
        for (int i = 0; i < 5000; i++) sb.Append((char)('a' + i % 26)).Append(i % 97 == 0 ? "\n" : "");
        string big = sb.ToString();
        Console.WriteLine(big);
        Console.WriteLine(big.Length);
        Console.Write('x'); Console.Write('y'); Console.WriteLine();
        Console.Out.Write(new char[] { 'p', 'q' }, 0, 2);
        Console.Out.Flush();
        Console.WriteLine(42);
    }
}
