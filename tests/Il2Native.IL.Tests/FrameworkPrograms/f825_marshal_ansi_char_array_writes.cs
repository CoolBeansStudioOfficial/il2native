// An ANSI ByValArray of chars both ways, as .NET marshals it on Unix (the ANSI code page is UTF-8): writing encodes the chars
// whole into the array's bytes, and chars that need more bytes than there are throw the encoder's ArgumentException, leaving the
// structure zero; a lone surrogate is U+FFFD's bytes; an embedded zero is a byte. Reading decodes the bytes whole: a surrogate
// pair from four bytes, a sequence cut at the end or broken is U+FFFD, and the rest of the array is zero.
// oracle: unix
// unix-out: wrote 61 62 63 64 07 00 00 00 \n
// unix-out: The output byte buffer is too small to contain the encoded data, encoding codepage '65001' and fallback 'System.Text.EncoderReplacementFallback'. (Parameter 'bytes') | 00 00 00 00 00 00 00 00 \n
// unix-out: Type could not be marshaled because the length of an embedded array instance does not match the declared length in the layout. | 00 00 00 00 00 00 00 00 \n
// unix-out: Type could not be marshaled because the length of an embedded array instance does not match the declared length in the layout. | 00 00 00 00 00 00 00 00 \n
// unix-out: wrote 61 00 62 63 07 00 00 00 \n
// unix-out: The output byte buffer is too small to contain the encoded data, encoding codepage '65001' and fallback 'System.Text.EncoderReplacementFallback'. (Parameter 'bytes') | 00 00 00 00 00 00 00 00 \n
// unix-out: The output byte buffer is too small to contain the encoded data, encoding codepage '65001' and fallback 'System.Text.EncoderReplacementFallback'. (Parameter 'bytes') | 00 00 00 00 00 00 00 00 \n
// unix-out: The output byte buffer is too small to contain the encoded data, encoding codepage '65001' and fallback 'System.Text.EncoderReplacementFallback'. (Parameter 'bytes') | 00 00 00 00 00 00 00 00 \n
// unix-out: Type could not be marshaled because the length of an embedded array instance does not match the declared length in the layout. | 00 00 00 00 00 00 00 00 \n
// unix-out: Unhandled exception. System.ArgumentException: The output byte buffer is too small to contain the encoded data, encoding codepage '65001' and fallback 'System.Text.EncoderReplacementFallback'. (Parameter 'bytes')\n
using System;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
public struct AnsiChars { [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public char[] C; public int After; }

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
public struct AnsiChars6 { [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public char[] C; public int After; }

static unsafe class Program
{
    static string Bytes(IntPtr p, int n)
    {
        var o = "";
        for (int i = 0; i < n; i++) o += ((byte*)p)[i].ToString("x2") + " ";
        return o;
    }

    static void Main()
    {
        var native = Marshal.AllocHGlobal(64);
        foreach (var s in new[] { "abcd", "éabc", "éé", "中ab", "a\0bc", "\ud800abc", "ab😀", "éa\0\0", "\ud800" + "a" })
        {
            new Span<byte>((void*)native, 64).Fill(0xEE);
            try
            {
                Marshal.StructureToPtr(new AnsiChars { C = s.ToCharArray(), After = 7 }, native, false);
                Console.WriteLine("wrote " + Bytes(native, 8));
            }
            catch (ArgumentException e) { Console.WriteLine(e.Message + " | " + Bytes(native, 8)); }
        }
        foreach (var s in new[] { "ééab", "ab😀" })
        {
            new Span<byte>((void*)native, 64).Fill(0xEE);
            Marshal.StructureToPtr(new AnsiChars6 { C = s.PadRight(6, '\0').ToCharArray(), After = 9 }, native, false);
            Console.WriteLine("wrote " + Bytes(native, 12));
        }
        foreach (var bytes in new byte[][] { [0xC3, 0xA9, 0x61, 0x62, 0, 0], [0xC3, 0x61, 0x62, 0x63, 0, 0], [0xF0, 0x9F, 0x98, 0x80, 0x61, 0],
                                             [0x61, 0x62, 0x63, 0x64, 0xC3, 0xA9], [0x61, 0x62, 0x63, 0x64, 0x65, 0xC3], [0xED, 0xA0, 0x80, 0x61, 0, 0x62] })
        {
            new Span<byte>((void*)native, 64).Clear();
            bytes.CopyTo(new Span<byte>((void*)native, 6));
            var back = Marshal.PtrToStructure<AnsiChars6>(native);
            var o = back.C.Length + ":";
            foreach (var c in back.C) o += ((int)c).ToString("x") + " ";
            Console.WriteLine(o);
        }
        Marshal.FreeHGlobal(native);
    }
}
