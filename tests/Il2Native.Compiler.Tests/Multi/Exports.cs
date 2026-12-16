using System.Runtime.InteropServices;
using Samples;

public static class Multi
{
    [UnmanagedCallersOnly(EntryPoint = "evaluate")]
    public static int Export(int x, int y) => Evaluate(x, y);

    public static int Evaluate(int x, int y) =>
        Arithmetic.Nested.Evaluate(x, y) ^ Arithmetic.Nested.Evaluate(y & 3, (long)x);
}
