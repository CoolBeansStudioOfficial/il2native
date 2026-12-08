// A ByValTStr field of SizeConst n holds at most n - 1 characters and a terminator: a longer string is cut, the buffer ends in a zero (ANSI and Unicode).
using System;
using System.Runtime.InteropServices;

[StructLayout(LayoutKind.Sequential)] struct Narrow { public int A; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)] public string Name; public int B; }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct Wide { public int A; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 8)] public string Name; public int B; }

static unsafe class Program
{
    static void Show<T>(T value, Func<T, string> name) where T : struct
    {
        int size = Marshal.SizeOf<T>();
        IntPtr p = Marshal.AllocHGlobal(size);
        try
        {
            new Span<byte>((void*)p, size).Fill(0xAA);
            Marshal.StructureToPtr(value, p, false);
            var bytes = new byte[size];
            Marshal.Copy(p, bytes, 0, size);
            Console.WriteLine(size + " " + Convert.ToHexString(bytes) + " " + name(Marshal.PtrToStructure<T>(p)));
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    static void Main()
    {
        foreach (var s in new[] { "abcdefghijk", "abcdefgh", "abcdefg", "abc", "", null })
        {
            Show(new Narrow { A = 1, Name = s, B = 2 }, v => v.Name + "/" + v.B);
            Show(new Wide { A = 1, Name = s, B = 2 }, v => v.Name + "/" + v.B);
        }
    }
}
