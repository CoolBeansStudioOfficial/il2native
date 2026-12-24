using System.Numerics;

namespace Canopy.Examples.Numbers;

[Table] public readonly partial record struct Pair(double D, double E, float F, float G, long L, long M, ulong U, ulong V, int I, int J, uint K);

[Fact(Combine.Only)] public readonly partial record struct Doubles(Ref<Pair> Pair, DoubleResults Values);
[Fact(Combine.Only)] public readonly partial record struct Floats(Ref<Pair> Pair, FloatResults Values);
[Fact(Combine.Only)] public readonly partial record struct Compared(Ref<Pair> Pair, Comparisons Values);
[Fact(Combine.Only)] public readonly partial record struct Converted(Ref<Pair> Pair, Conversions Values);
[Fact(Combine.Only)] public readonly partial record struct Longs(Ref<Pair> Pair, LongResults Values);
[Fact(Combine.Only)] public readonly partial record struct Ints(Ref<Pair> Pair, IntResults Values);

public readonly record struct DoubleResults(double Sum, double Difference, double Product, double Quotient, double Negative, double OfFloat, double OfLong, double OfULong);
public readonly record struct FloatResults(float Sum, float Difference, float Product, float Quotient, float Negative, float OfDouble, float OfLong, float OfULong);
public readonly record struct Comparisons(bool Less, bool AtMost, bool Equal, bool Differs, bool LessF, bool AtMostF, bool EqualF, bool LessL, bool LessU, bool AtMostU);
public readonly record struct Conversions(long D64, ulong U64, int D32, uint U32, short S, byte B, long F64, int F32);
public readonly record struct LongResults(long Product, long Quotient, long Rest, long Left, long Right, long Logical, long Saturated, long Less, ulong UQuotient, ulong URest, ulong USaturated, ulong ULess, int Counts, ulong Turned);
public readonly record struct IntResults(int Product, int Quotient, int Rest, int Left, int Right, int Logical, int Saturated, int Less, uint UQuotient, uint USaturated, uint ULess, int Counts, uint Turned, int Mixed);

/// <summary>Every operation on numbers, for comparing devices bit by bit.</summary>
[Stage(Reads = [typeof(Pair)])]
public static class Arithmetics
{
    [Rule] static Facts<Doubles> OnDoubles(Table<Pair> pairs) => from p in pairs.Rows
        select new Doubles(p, new(p.D + p.E, p.D - p.E, p.D * p.E, p.D / p.E, -p.D, p.F, p.L, p.U));

    [Rule] static Facts<Floats> OnFloats(Table<Pair> pairs) => from p in pairs.Rows
        select new Floats(p, new(p.F + p.G, p.F - p.G, p.F * p.G, p.F / p.G, -p.F, (float)p.D, Single(p.L), p.U));

    // A conversion in a row function, which scalar has to get right as well.
    static float Single(long number) => number;

    [Rule] static Facts<Compared> Compare(Table<Pair> pairs) => from p in pairs.Rows
        select new Compared(p, new(p.D < p.E, p.D <= p.E, p.D == p.E, p.D != p.E, p.F < p.G, p.F <= p.G, p.F == p.G, p.L < p.M, p.U < p.V, p.U <= p.V));

    [Rule] static Facts<Converted> Convert(Table<Pair> pairs) => from p in pairs.Rows
        select new Converted(p, new((long)p.D, (ulong)p.D, (int)p.D, (uint)p.D, (short)p.D, (byte)p.D, (long)p.F, (int)p.F));

    [Rule] static Facts<Longs> OnLongs(Table<Pair> pairs) => from p in pairs.Rows
        select new Longs(p, new(
            p.L * p.M, Arithmetic.Divide(p.L, p.M, 7), Arithmetic.Remainder(p.L, p.M, 7), p.L << p.I, p.L >> p.I, p.L >>> p.I,
            Arithmetic.AddSaturating(p.L, p.M), Arithmetic.SubtractSaturating(p.L, p.M), Arithmetic.Divide(p.U, p.V, 7), Arithmetic.Remainder(p.U, p.V, 7),
            Arithmetic.AddSaturating(p.U, p.V), Arithmetic.SubtractSaturating(p.U, p.V),
            BitOperations.PopCount(p.U) + 100 * BitOperations.LeadingZeroCount(p.U) + 10000 * BitOperations.TrailingZeroCount(p.U),
            BitOperations.RotateLeft(p.U, p.I) ^ BitOperations.RotateRight(p.V, p.J)));

    [Rule] static Facts<Ints> OnInts(Table<Pair> pairs) => from p in pairs.Rows
        select new Ints(p, new(
            p.I * p.J, Arithmetic.Divide(p.I, p.J, 7), Arithmetic.Remainder(p.I, p.J, 7), p.I << p.J, p.I >> p.J, p.I >>> p.J,
            Arithmetic.AddSaturating(p.I, p.J), Arithmetic.SubtractSaturating(p.I, p.J), Arithmetic.Divide(p.K, (uint)p.J, 7),
            Arithmetic.AddSaturating(p.K, (uint)p.J), Arithmetic.SubtractSaturating(p.K, (uint)p.J),
            BitOperations.PopCount(p.K) + 100 * BitOperations.LeadingZeroCount(p.K) + 10000 * BitOperations.TrailingZeroCount(p.K),
            BitOperations.RotateLeft(p.K, p.I) ^ BitOperations.RotateRight(p.K, p.J),
            (sbyte)p.I + (byte)p.J * (short)p.I - (ushort)p.J + Math.Min(p.I, p.J) - Math.Max((sbyte)p.I, (sbyte)p.J)));

    [Rule] static Bytes Numbers(Table<Pair> pairs) =>
        (from p in pairs.Rows orderby p.U descending, p.L, p.J, p select p).WriteBytes(p =>
            Write.Unsigned(p.U) + Write.Signed(p.L) + Write.Signed(p.I) + Write.Unsigned(p.K) + Write.UInt64(p.V));
}

[Pipeline(
    Inputs = [typeof(Pair)], Stages = [typeof(Arithmetics)],
    Outputs = [typeof(Doubles), typeof(Floats), typeof(Compared), typeof(Converted), typeof(Longs), typeof(Ints)])]
public static partial class Calculate;
