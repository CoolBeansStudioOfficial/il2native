// decoder idiom: on (only UTF-8 encodings, none throwing, no DecoderFallback set)
// The UTF-8 decoder idiom (Lower/ConsoleIdiom.cs, docs/SIZE-HELLO.md section 8): UTF8Encoding's GetCharCountCommon and
// GetCharsCommon become Il2Native.Runtime.Utf8Decoder's. The chars are .NET's: valid text of 1 to 4 byte sequences, each
// invalid subsequence one U+FFFD (lone continuation bytes, overlongs, surrogates, out of range, truncated sequences in the
// middle and at the end), through GetString, GetCharCount, GetChars of arrays, spans and pointers, TryGetChars, a
// non-sealed UTF8Encoding and Marshal.PtrToStringUTF8; a destination too small throws the same ArgumentException, and the
// arguments are checked as before.
using System;
using System.Runtime.InteropServices;
using System.Text;

static class Program
{
    static string Hex(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s) sb.Append(((int)c).ToString("X4")).Append(' ');
        return sb.ToString().TrimEnd();
    }

    static unsafe void Main()
    {
        byte[][] inputs =
        [
            [],
            "plain ascii"u8.ToArray(),
            [0x41, 0xC3, 0xA9, 0xE4, 0xB8, 0xAD, 0xF0, 0x9F, 0x98, 0x80, 0x42],
            [0x80, 0x41],
            [0xC0, 0xAF, 0x41],
            [0xE0, 0x80, 0xAF],
            [0xED, 0xA0, 0x80, 0x41],
            [0xF4, 0x90, 0x80, 0x80],
            [0xF0, 0x9F, 0x98, 0x41, 0xE4, 0xB8],
            [0x41, 0xFF, 0xFE, 0x42, 0xC3],
            [0xE4, 0xB8, 0xAD, 0xF0, 0x9F],
        ];
        Encoding nonSealed = new UTF8Encoding(false);
        foreach (var b in inputs)
        {
            string s = Encoding.UTF8.GetString(b);
            Console.WriteLine($"{b.Length} bytes -> {Encoding.UTF8.GetCharCount(b)} chars: {Hex(s)}");
            if (nonSealed.GetString(b) != s || nonSealed.GetCharCount(b) != s.Length) Console.WriteLine("  the non-sealed UTF8Encoding differs");
            char[] dst = new char[s.Length + 2];
            int n = Encoding.UTF8.GetChars(b, 0, b.Length, dst, 1);
            if (n != s.Length || new string(dst, 1, n) != s) Console.WriteLine("  GetChars into an array differs");
            fixed (byte* pb = b)
            {
                if (b.Length > 0 && Marshal.PtrToStringUTF8((IntPtr)pb, b.Length) != s) Console.WriteLine("  PtrToStringUTF8 differs");
                if (s.Length > 0)
                {
                    char* small = stackalloc char[s.Length - 1];
                    try { Encoding.UTF8.GetChars(pb, b.Length, small, s.Length - 1); Console.WriteLine("  no throw"); }
                    catch (ArgumentException e) { Console.WriteLine("  " + e.GetType().Name + " " + e.ParamName + ": " + e.Message); }
                    Console.WriteLine("  TryGetChars into one char less: " + Encoding.UTF8.TryGetChars(b, new Span<char>(small, s.Length - 1), out int w) + " " + w);
                }
            }
        }
        try { Encoding.UTF8.GetCharCount((byte*)null, 1); } catch (ArgumentNullException e) { Console.WriteLine(e.GetType().Name + " " + e.ParamName); }
        try { fixed (byte* p = inputs[1]) Encoding.UTF8.GetCharCount(p, -1); } catch (ArgumentOutOfRangeException e) { Console.WriteLine(e.GetType().Name + " " + e.ParamName); }
        try { fixed (byte* p = inputs[1]) Encoding.UTF8.GetChars(p, 1, (char*)null, 1); } catch (ArgumentNullException e) { Console.WriteLine(e.GetType().Name + " " + e.ParamName); }
    }
}
