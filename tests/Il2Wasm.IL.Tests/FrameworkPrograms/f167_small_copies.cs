// Copies of 0 to 70 bytes, apart and over their own source in both directions (the 16-byte path of rt.copy reads its first and last words
// before it writes either): each against a byte-by-byte copy.
using System;

static class P
{
    static int bad;

    static void Main()
    {
        for (int n = 0; n <= 70; n++)
            for (int sOff = 0; sOff <= 20; sOff += 1)
                for (int dOff = 0; dOff <= 20; dOff += 1)
                {
                    var a = new byte[100]; var b = new byte[100]; var c = new char[100]; var e = new char[100];
                    for (int i = 0; i < 100; i++) { a[i] = (byte)(i * 7 + 3); b[i] = a[i]; c[i] = (char)(i * 257 + 5); e[i] = c[i]; }
                    // bytes within one array (Array.Copy: memmove semantics)
                    Array.Copy(a, sOff, a, dOff, n);
                    var tmp = new byte[n]; for (int i = 0; i < n; i++) tmp[i] = b[sOff + i];
                    for (int i = 0; i < n; i++) b[dOff + i] = tmp[i];
                    for (int i = 0; i < 100; i++) if (a[i] != b[i]) { if (bad++ < 5) Console.WriteLine("bytes n=" + n + " s=" + sOff + " d=" + dOff + " at " + i); break; }
                    // chars through a span
                    new Span<char>(c, sOff, n).CopyTo(new Span<char>(c, dOff, n));
                    var t2 = new char[n]; for (int i = 0; i < n; i++) t2[i] = e[sOff + i];
                    for (int i = 0; i < n; i++) e[dOff + i] = t2[i];
                    for (int i = 0; i < 100; i++) if (c[i] != e[i]) { if (bad++ < 5) Console.WriteLine("chars n=" + n + " s=" + sOff + " d=" + dOff + " at " + i); break; }
                }
        Console.WriteLine(bad == 0 ? "ok" : "bad " + bad);
    }
}
