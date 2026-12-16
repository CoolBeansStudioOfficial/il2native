using System.Runtime.InteropServices;
using Samples;

public static class Multi
{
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
