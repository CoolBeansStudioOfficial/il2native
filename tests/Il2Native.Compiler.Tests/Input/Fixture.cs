public static class Fixture
{
    [System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "bits_λ",
        CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    static int ExportBits(int value, int count) => Bits(value, count);

    [System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint = "wide_64")]
    static long ExportWide(int count, long value) => Accumulate(count, value);

    static int Shared() => -65;
    static int First() => Shared() * -2;
    static int Second() => Shared() + 153;
    static int Difference(int a, int b) => a - b;
    static int Mix(int a, int b, int c, int d, int e) => Difference(e, a) + b * c - d;
    static int Reassign(int value)
    {
        int initial = First();
        int saved = Difference(initial, value);
        int changed = Difference(value, value = Second());
        return Difference(saved, changed) + value * initial;
    }

    static int Rotate(int a, int b, int n)
    {
        if (n < 0) return -1;
        while (n > 0)
        {
            (a, b) = (b, a);
            n--;
        }
        return Difference(a, b);
    }

    static int Choose(int a, int b) => Difference(a, (uint)a < (uint)b ? First() : Second());

    static int Dispatch(int key, int seed) => Difference(seed, key switch
    {
        0 or 4 => seed + 5,
        1 => First(),
        2 => Second(),
        3 => seed * 7,
        6 => Shared(),
        _ => -19
    });

    static int CheckDispatch()
    {
        int hash = 0;
        for (int key = -1; key <= 7; key++)
            hash = hash * 31 + Dispatch(key, key + 17);
        return hash;
    }

    static void Ignore(long a) => Difference((int)a, 5);
    static long Pick(int key, long left, int right) => Accumulate(2, key == 0 ? left : right);
    public static long Accumulate(int count, long seed)
    {
        long value = seed;
        while (count > 0)
        {
            value = value * 4294967297L + count;
            count--;
        }
        return value;
    }

    static int Wide(int x)
    {
        long a = Accumulate(3, long.MinValue + x);
        Ignore(a);
        long b = (long)(uint)x;
        long joined = Pick(x, a, x) + Pick(0, a, x);
        return (int)a + (a < b ? 17 : -11) + ((ulong)a > (ulong)b ? 73 : -5)
            + (b > int.MaxValue ? 1024 : 0) + (int)joined;
    }

    static bool Negative(long value) => value < 0;
    static short Combine(sbyte a, byte b, short c, ushort d, char e, bool negative)
        => (short)((negative ? -a : a) + b * 257 + c * 13 + d - e);

    public static int Bits(int x, int count)
    {
        long input = ((long)x << 32) | (uint)~x;
        long shifted = (input << count) ^ (input >> count) ^ (~input >>> count);
        long product = -shifted * 0x123456789abcdefL;
        int high = (int)(product >>> 32);
        int mixed = ((-x << count) | (x >>> count)) ^ (~x >> count);
        int small = Combine((sbyte)shifted, (byte)product, (short)input, (ushort)x, (char)high, Negative(product));
        return high ^ mixed ^ (small * 65537) ^ (int)(product & shifted);
    }

    public static int Main() => Bits(0x13579bdf, 37) + Wide(Shared()) + Wide(First()) + CheckDispatch()
        + Rotate(27, 4, 3) + Rotate(27, 4, 0) * 2 + Rotate(1, 2, -3)
        + Choose(-1, 1) + Choose(2, 4) + Mix(First(), Shared(), 64, int.MinValue, Second())
        + Difference(int.MaxValue, -1) + Reassign(Shared());

    // The importer must never visit an unreachable body.
    static void Unused() => throw new Exception();
}
