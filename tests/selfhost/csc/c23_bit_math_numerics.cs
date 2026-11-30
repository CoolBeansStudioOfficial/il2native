using System; using System.Numerics; using System.Runtime.Intrinsics;
class M { static void Main() {
    BigInteger b = BigInteger.Pow(2, 100) + 12345; Console.WriteLine(b + " " + (b % 97) + BigInteger.Parse("123456789012345678901234567890").GetBitLength());
    Console.WriteLine(BitOperations.PopCount(0xF0F0u) + BitOperations.LeadingZeroCount(1u) + BitOperations.RotateLeft(1u, 31) + (int)BitOperations.Log2(1024u));
    Console.WriteLine(Math.Round(2.5) + Math.Round(3.5, MidpointRounding.AwayFromZero) + Math.Floor(-1.1) + Math.Ceiling(1.1) + Math.Truncate(-2.7) + Math.Sign(-3) + Math.Abs(-4.5) + Math.Pow(2, 10) + Math.Sqrt(2) + Math.Atan2(1, 1) + Math.Log10(1000));
    Console.WriteLine(float.NaN == float.NaN); Console.WriteLine(double.IsInfinity(1 / 0.0) + " " + (0.0 / 0.0).ToString() + (-0.0).ToString() + double.Epsilon + float.MaxValue + decimal.MaxValue + (decimal)1.1 / 3 + int.MinValue / -1L);
    Console.WriteLine(Complex.Multiply(new Complex(1, 2), new Complex(3, 4)) + " " + new Vector3(1, 2, 3).Length() + Vector.IsHardwareAccelerated.GetType().Name + (new Vector<int>(3) + Vector<int>.One)[0] + Matrix4x4.Identity.M11 + Quaternion.Identity.W);
    Console.WriteLine(Int128.MaxValue + " " + UInt128.MaxValue + (Half)1.5 + (nint)5 + (nuint)7); Console.WriteLine(Math.BigMul(ulong.MaxValue, 3UL, out var lo) + " " + lo + Math.DivRem(17, 5).Remainder + Math.Clamp(15, 0, 10) + Math.FusedMultiplyAdd(2.0, 3.0, 1.0)); } }
