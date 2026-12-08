// Math.Sqrt and MathF.Sqrt are taken of max(x, -infinity), the same value (the engine's sqrtsd otherwise waits for the
// register's last writer, a chain from one loop iteration to the next: nbody 2.8 ms to 1.8). Every kind of input keeps
// its result: zeros of both signs, negatives, infinities, NaN of both signs with payloads (quiet and signalling), subnormals,
// the largest value, and a loop that sums roots; the roots are also stored (an array: every store canonicalises a NaN, so
// its bits are the same with and without the instruction). IL2NATIVE_NO_SQRT_BREAK=1: the plain instruction.
// IL2NATIVE_SQRT_BREAK_BREAK=1 (max(x, 0) instead: not the same value) gives a negative input's root as 0.
using System;

static class Program
{
    static string D(double v) => double.IsNaN(v) ? "NaN" : BitConverter.DoubleToInt64Bits(v).ToString("x");
    static string F(float v) => float.IsNaN(v) ? "NaN" : BitConverter.SingleToInt32Bits(v).ToString("x");

    static int Main()
    {
        double[] ds =
        {
            BitConverter.Int64BitsToDouble(0x7FF8000000000001), BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8000000000000)),
            BitConverter.Int64BitsToDouble(0x7FF0000000000001), BitConverter.Int64BitsToDouble(unchecked((long)0xFFF0000000000001)),
            BitConverter.Int64BitsToDouble(0x7FFFFFFFFFFFFFFF), BitConverter.Int64BitsToDouble(unchecked((long)0xFFFFFFFFFFFFFFFF)),
            0.0, -0.0, 1.0, 2.0, 4.0, -1.0, -4.0, double.PositiveInfinity, double.NegativeInfinity, double.NaN, double.Epsilon, 5e-324 * 3,
            double.MaxValue, double.MinValue, 1e-310, 0.5, 123456789.123,
        };
        foreach (var d in ds) Console.WriteLine("d " + D(d) + " " + D(Math.Sqrt(d)) + " " + D(Math.Sqrt(d) * Math.Sqrt(d)) + " " + double.IsNaN(Math.Sqrt(d)));
        float[] fs =
        {
            BitConverter.Int32BitsToSingle(0x7FC00001), BitConverter.Int32BitsToSingle(unchecked((int)0xFFC00000)),
            BitConverter.Int32BitsToSingle(0x7F800001), BitConverter.Int32BitsToSingle(unchecked((int)0xFF800001)), BitConverter.Int32BitsToSingle(0x7FFFFFFF),
            0f, -0f, 1f, 2f, 9f, -1f, float.PositiveInfinity, float.NegativeInfinity, float.NaN, float.Epsilon, float.MaxValue, float.MinValue, 1e-40f, 0.25f,
        };
        foreach (var f in fs) Console.WriteLine("f " + F(f) + " " + F(MathF.Sqrt(f)) + " " + float.IsNaN(MathF.Sqrt(f)));
        // (stored: through an array)
        var darr = new double[ds.Length]; var farr = new float[fs.Length];
        for (int i = 0; i < ds.Length; i++) darr[i] = Math.Sqrt(ds[i]);
        for (int i = 0; i < fs.Length; i++) farr[i] = MathF.Sqrt(fs[i]);
        for (int i = 0; i < ds.Length; i++) Console.WriteLine("ds " + D(darr[i]));
        for (int i = 0; i < fs.Length; i++) Console.WriteLine("fs " + F(farr[i]));
        double s = 0; float t = 0;
        for (int i = -5; i < 2000; i++) { s += Math.Sqrt(Math.Abs(i) * 0.37); t += MathF.Sqrt(Math.Abs(i) * 0.37f); }
        Console.WriteLine("sum " + D(s) + " " + F(t));
        return 0;
    }
}
