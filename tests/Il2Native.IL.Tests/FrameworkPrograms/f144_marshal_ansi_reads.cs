// Reading an ANSI ByValArray of chars from native bytes beyond ASCII (UTF-8 sequences, an invalid byte, an embedded zero): the
// characters that come out, as .NET decodes the bytes in the system's ANSI code page (UTF-8 on Unix, as in WebAssembly).
// oracle: unix
// unix-out: 4:e9 61 62 0 \n
// unix-out: 4:fffd 61 62 63 \n
// unix-out: 4:61 0 62 63 \n
// unix-out: 4:4e2d 64 0 0 \n
// unix-out: 61\n
// unix-out: fffd\n
// unix-out: fffd\n
// unix-out: fffd\n
using System;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
public struct AnsiChars { [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public char[] C; public int After; }

[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
public struct AnsiChar { public char C; public int After; }

static unsafe class Program
{
    static void Main()
    {
        var native = Marshal.AllocHGlobal(64);
        foreach (var bytes in new byte[][] { [0xC3, 0xA9, 0x61, 0x62], [0xFF, 0x61, 0x62, 0x63], [0x61, 0x00, 0x62, 0x63], [0xE4, 0xB8, 0xAD, 0x64] })
        {
            new Span<byte>((void*)native, 64).Clear();
            bytes.CopyTo(new Span<byte>((void*)native, 4));
            var back = Marshal.PtrToStructure<AnsiChars>(native);
            var s = back.C.Length + ":";
            foreach (var c in back.C) s += ((int)c).ToString("x") + " ";
            Console.WriteLine(s);
        }
        foreach (var b in new byte[] { 0x61, 0xE9, 0xFF, 0xC3 })
        {
            new Span<byte>((void*)native, 64).Clear();
            *(byte*)native = b;
            var back = Marshal.PtrToStructure<AnsiChar>(native);
            Console.WriteLine(((int)back.C).ToString("x"));
        }
        Marshal.FreeHGlobal(native);
    }
}
