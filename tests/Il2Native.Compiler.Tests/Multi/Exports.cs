using System.Runtime.InteropServices;
using Samples;

public static class Multi
{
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
