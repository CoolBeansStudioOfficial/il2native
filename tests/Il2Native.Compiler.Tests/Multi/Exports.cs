using System.Runtime.InteropServices;
using Samples;

public static class Multi
{
    [UnmanagedCallersOnly(EntryPoint = "allocations")]
    public static unsafe int Allocations(int count)
    {
        byte* first = null;
        for (int i = 0; i < count; i++)
        {
#pragma warning disable CA2014 // Exercise localloc lifetime across a loop backedge.
            byte* current = stackalloc byte[3];
#pragma warning restore CA2014
            if (i == 0) first = current;
            if (((nuint)current & 15) != 0 || current[2] != 0) return -1;
            current[2] = (byte)(i + 1);
        }
        return first[2];
    }

    [UnmanagedCallersOnly(EntryPoint = "frame")]
    public static int ExportFrame(int count, int depth, int divisor) => Frame(count, depth, divisor);

    public static unsafe int Frame(int count, int depth, int divisor)
    {
        int* buffer = stackalloc int[count];
        if (count == 0) return buffer == null ? 1 : -1;
        int old = buffer[count - 1];
        buffer[count - 1] = depth + 7;
        int child = depth == 0 ? 100 / divisor : Frame(count, depth - 1, divisor);
        return old + child + buffer[count - 1];
    }

    [UnmanagedCallersOnly(EntryPoint = "index")]
    public static unsafe long Index(nint* p, int index, nint replacement)
    {
        nint* slot = p + index;
        long previous = *slot;
        *slot = replacement;
        return previous;
    }

    [UnmanagedCallersOnly(EntryPoint = "distance")]
    public static unsafe long Distance(nint* left, nint* right) => left - right;

    [UnmanagedCallersOnly(EntryPoint = "scan")]
    public static unsafe long Scan(int* p, int count)
    {
        long total = 0;
        for (int* end = p + count; p < end; p++) total += *p;
        return total;
    }

    [UnmanagedCallersOnly(EntryPoint = "peek")]
    public static unsafe long Peek(void* p, int mode) => mode switch
    {
        0 => *(sbyte*)p, 1 => *(byte*)p, 2 => *(short*)p, 3 => *(ushort*)p,
        4 => *(int*)p, 5 => *(uint*)p, 6 => *(long*)p, _ => *(nint*)p
    };

    [UnmanagedCallersOnly(EntryPoint = "poke")]
    public static unsafe void Poke(void* p, long value, int mode)
    {
        switch (mode)
        {
            case 0: *(byte*)p = (byte)value; break;
            case 1: *(short*)p = (short)value; break;
            case 2: *(int*)p = (int)value; break;
            case 3: *(long*)p = value; break;
            default: *(nint*)p = (nint)value; break;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "swap")]
    public static unsafe double Swap(void* p, double value, int single)
    {
        if (single == 0)
        {
            double previous = *(double*)p;
            *(double*)p = value;
            return previous;
        }
        float old = *(float*)p;
        *(float*)p = (float)value;
        return old;
    }

    private static nuint address;

    [UnmanagedCallersOnly(EntryPoint = "address")]
    public static nuint Address(nuint value)
    {
        address = value;
        return address;
    }

    [UnmanagedCallersOnly(EntryPoint = "native")]
    public static long Native(long value, int mode) => mode switch
    {
        0 => (nint)value, 1 => (long)(nuint)value,
        2 => checked((nint)value), 3 => (long)checked((nuint)value),
        4 => checked((nint)unchecked((ulong)value)),
        _ => (long)checked((nuint)unchecked((ulong)value))
    };

    [UnmanagedCallersOnly(EntryPoint = "cast")]
    public static long ExportCast(long x, double y, int mode) => Cast(x, y, mode);

    public static long Cast(long x, double y, int mode) => mode switch
    {
        0 => checked((sbyte)x),
        1 => checked((byte)x),
        2 => checked((short)x),
        3 => checked((ushort)x),
        4 => checked((int)x),
        5 => checked((uint)x),
        6 => checked((long)x),
        7 => (long)checked((ulong)x),
        8 => checked((sbyte)unchecked((ulong)x)),
        9 => checked((byte)unchecked((ulong)x)),
        10 => checked((short)unchecked((ulong)x)),
        11 => checked((ushort)unchecked((ulong)x)),
        12 => checked((int)unchecked((ulong)x)),
        13 => checked((uint)unchecked((ulong)x)),
        14 => checked((long)unchecked((ulong)x)),
        15 => (long)checked((ulong)unchecked((ulong)x)),
        16 => checked((sbyte)unchecked((int)x)),
        17 => checked((byte)unchecked((int)x)),
        18 => checked((short)unchecked((int)x)),
        19 => checked((ushort)unchecked((int)x)),
        20 => checked((int)unchecked((int)x)),
        21 => checked((uint)unchecked((int)x)),
        22 => checked((long)unchecked((int)x)),
        23 => (long)checked((ulong)unchecked((int)x)),
        24 => checked((sbyte)unchecked((uint)x)),
        25 => checked((byte)unchecked((uint)x)),
        26 => checked((short)unchecked((uint)x)),
        27 => checked((ushort)unchecked((uint)x)),
        28 => checked((int)unchecked((uint)x)),
        29 => checked((uint)unchecked((uint)x)),
        30 => checked((long)unchecked((uint)x)),
        31 => (long)checked((ulong)unchecked((uint)x)),
        32 => checked((sbyte)y),
        33 => checked((byte)y),
        34 => checked((short)y),
        35 => checked((ushort)y),
        36 => checked((int)y),
        37 => checked((uint)y),
        38 => checked((long)y),
        39 => (long)checked((ulong)y),
        40 => checked((sbyte)(float)y),
        41 => checked((byte)(float)y),
        42 => checked((short)(float)y),
        43 => checked((ushort)(float)y),
        44 => checked((int)(float)y),
        45 => checked((uint)(float)y),
        46 => checked((long)(float)y),
        _ => (long)checked((ulong)(float)y),
    };

    [UnmanagedCallersOnly(EntryPoint = "integer")]
    public static long ExportInteger(long x, long y, int mode) => Integer(x, y, mode);

    public static long Integer(long x, long y, int mode) => mode switch
    {
        0 => (int)x / (int)y, 1 => (int)x % (int)y,
        2 => (uint)x / (uint)y, 3 => (uint)x % (uint)y,
        4 => x / y, 5 => x % y,
        6 => (long)((ulong)x / (ulong)y), 7 => (long)((ulong)x % (ulong)y),
        8 => checked(unchecked((int)x) + unchecked((int)y)),
        9 => checked(unchecked((uint)x) + unchecked((uint)y)),
        10 => checked(unchecked((int)x) * unchecked((int)y)),
        11 => checked(unchecked((uint)x) * unchecked((uint)y)),
        12 => checked(unchecked((int)x) - unchecked((int)y)),
        13 => checked(unchecked((uint)x) - unchecked((uint)y)),
        14 => checked(x + y), 15 => (long)checked(unchecked((ulong)x) + unchecked((ulong)y)),
        16 => checked(x * y), 17 => (long)checked(unchecked((ulong)x) * unchecked((ulong)y)),
        18 => checked(x - y), _ => (long)checked(unchecked((ulong)x) - unchecked((ulong)y))
    };

    private static int progress;

    [UnmanagedCallersOnly(EntryPoint = "attempt")]
    public static void Attempt(int y)
    {
        progress = 1;
        Integer(17, y, 0);
        progress = 2;
    }

    [UnmanagedCallersOnly(EntryPoint = "progress")]
    public static int Progress() => progress;

    [UnmanagedCallersOnly(EntryPoint = "truncate")]
    public static long ExportTruncate(double input, int mode) => Truncate(input, mode);

    public static long Truncate(double input, int mode) => mode switch
    {
        0 => (int)input, 1 => (uint)input, 2 => (long)input, 3 => (long)(ulong)input,
        4 => (int)(float)input, 5 => (uint)(float)input, 6 => (long)(float)input,
        7 => (long)(ulong)(float)input, 8 => (sbyte)input, 9 => (byte)input,
        10 => (short)input, _ => (ushort)input
    };

    private static float scale = 1.25f;
    private static double stored;

    [UnmanagedCallersOnly(EntryPoint = "single")]
    public static float ExportSingle(float x, float y) => Single(x, y);

    public static float Single(float x, float y) => -(x / y) * scale;

    [UnmanagedCallersOnly(EntryPoint = "ratio")]
    public static double ExportRatio(double x, double y) => Ratio(x, y);

    public static double Ratio(double x, double y)
    {
        stored = x / y;
        return stored;
    }

    [UnmanagedCallersOnly(EntryPoint = "convert")]
    public static double ExportConvert(long x, double y) => ConvertWidths(x, y);

    public static double ConvertWidths(long x, double y) => (double)(float)y + (double)(ulong)x - x * 0.25;

    [UnmanagedCallersOnly(EntryPoint = "order")]
    public static int ExportOrder(double x, double y) => Order(x, y);

    public static int Order(double x, double y) =>
        (x < y ? 1 : 0) | (x <= y ? 2 : 0) | (x > y ? 4 : 0) |
        (x >= y ? 8 : 0) | (x == y ? 16 : 0) | (x != y ? 32 : 0);

    [UnmanagedCallersOnly(EntryPoint = "init")]
    public static long ExportInit(int stage) => Init(stage);

    public static long Init(int stage)
    {
        if (stage == 0) return Arithmetic.Runs;
        if (stage == 1) return Arithmetic.Strict.Touch();
        if (stage == 2) return Arithmetic.Strict.Value;
        if (stage == 3) return Arithmetic.Lazy.Value;
        if (stage == 5) return Arithmetic.Constants.Seed + Arithmetic.Constants.Bias + Arithmetic.Constants.Counter++;
        return Arithmetic.Lazy.NoFieldAccess();
    }

    private static short last;

    static void Forward(int delta) => Arithmetic.Nested.Update(delta);

    [UnmanagedCallersOnly(EntryPoint = "step")]
    public static long ExportStep(int delta) => Step(delta);

    public static long Step(int delta)
    {
        long before = Arithmetic.Nested.Total;
        Forward(delta);
        long first = Arithmetic.Nested.Total;
        int saved = last;
        Arithmetic.Nested.Recur(delta & 3);
        long result = before ^ first ^ (Arithmetic.Nested.Total * 7) ^ (saved + last);
        last = (short)delta;
        return result + last;
    }

    [UnmanagedCallersOnly(EntryPoint = "reset")]
    public static void Reset()
    {
        Arithmetic.Nested.Total = 0;
        last = 0;
    }

    [UnmanagedCallersOnly(EntryPoint = "evaluate")]
    public static int Export(int x, int y) => Evaluate(x, y);

    public static int Evaluate(int x, int y) =>
        Arithmetic.Nested.Evaluate(x, y) ^ Arithmetic.Nested.Evaluate(y & 3, (long)x);
}
