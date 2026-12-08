// The heap report at exit (the leak check's build, docs/MEMORY-IR.md) follows every word of the statics, and of what they
// reach, that looks like an address. Here such words point into the memory of a large array that was freed and then cut into
// pages, which until they are taken keep the array's bytes, header too: the walk must take them for no block (it once read a
// page's size from those bytes and ran off the memory's end, after the program's own output: an unhandled exception's
// report then a trap). Under .NET the words are only numbers and the addresses never meet the test below, whose answer
// changes nothing printed.
using System;

unsafe class Program
{
    static nint[] s_words;
    static byte[] s_guard;
    static object[] s_keep;

    static void Main()
    {
        var big = new byte[512 * 1024];
        Array.Fill(big, (byte)0x11);
        s_guard = new byte[64 * 1024]; // (after it: the freed array is a free run, not the heap's top)
        s_keep = new object[64];
        nint start;
        fixed (byte* p = big) start = (nint)p;
        s_words = new nint[big.Length / 1024];
        for (int i = 0; i < s_words.Length; i++) s_words[i] = start + i * 1024 + 40;
        Console.WriteLine(big[12345]);
        big = null;
        // (arrays of sizes not used yet, one each, until one is the first page of a 64 KiB chunk cut from the freed array:
        // its three other pages are on the empty list, still holding the array's bytes)
        long sum = 0;
        for (int i = 0; i < s_keep.Length; i++)
        {
            var a = new int[300 + i * 3];
            a[0] = i;
            sum += a[0] + a.Length;
            s_keep[i] = a;
            nint at;
            fixed (int* q = a) at = (nint)q;
            if (at >= start && at < start + 512 * 1024 && (at & 0xFFFF) < 0x4000) break;
        }
        Console.WriteLine($"{s_words.Length} {s_guard.Length} {(sum > 0 ? "sum" : "none")}");
    }
}
