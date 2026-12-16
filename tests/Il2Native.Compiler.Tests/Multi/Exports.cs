using System.Runtime.InteropServices;
using Samples;

public static class Multi
{
    private static short last;

    static void Forward(int delta) => Arithmetic.Nested.Update(delta);

    [UnmanagedCallersOnly(EntryPoint = "step")]
    public static long ExportStep(int delta) => Step(delta);

    public static long Step(int delta)
    {
        long before = Arithmetic.Nested.Total;
        Forward(delta);
        long result = before ^ Arithmetic.Nested.Total ^ last;
        last = (short)delta;
        return result;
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
