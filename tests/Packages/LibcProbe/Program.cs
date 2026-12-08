// A P/Invoke into a native library built with il2native's small C library (native/libc; tools/native.mjs libc).
// The expected output is expected.txt (the values are the C code's, worked out by hand).
using System;
using System.Runtime.InteropServices;

static unsafe class Program
{
    [DllImport("libcprobe")] static extern int lc_add(int a, int b);
    [DllImport("libcprobe")] static extern int lc_copy_sum(int[] p, int n);
    [DllImport("libcprobe")] static extern int lc_dup_len([MarshalAs(UnmanagedType.LPStr)] string s);
    [DllImport("libcprobe")] static extern int lc_grow(int n);
    [DllImport("libcprobe")] static extern int lc_big(int mib);
    [DllImport("libcprobe")] static extern int lc_calloc(int n);

    static void Main()
    {
        Console.WriteLine($"add {lc_add(40, 2)}");
        var values = new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
        Console.WriteLine($"copy sum {lc_copy_sum(values, values.Length)}");
        Console.WriteLine($"dup len {lc_dup_len("hello, world")}");
        Console.WriteLine($"grow {lc_grow(1000)}");
        Console.WriteLine($"big {lc_big(24)}");
        Console.WriteLine($"calloc {lc_calloc(100)}");
        // (the managed heap and the native one stay apart: a managed allocation between the calls is fine)
        var keep = new byte[1 << 20];
        Console.WriteLine($"after {lc_copy_sum(values, 5)} {keep.Length}");
    }
}
