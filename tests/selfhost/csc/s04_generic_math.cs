using System;
using System.Numerics;

interface IShape<TSelf> where TSelf : IShape<TSelf>
{
    static abstract TSelf Unit { get; }
    static abstract TSelf operator +(TSelf a, TSelf b);
    double Size { get; }
}

readonly struct Length(double v) : IShape<Length>
{
    public double Size => v;
    public static Length Unit => new(1);
    public static Length operator +(Length a, Length b) => new(a.Size + b.Size);
}

static class Program
{
    static T Sum<T>(ReadOnlySpan<T> values) where T : INumber<T>
    {
        T total = T.Zero;
        foreach (var v in values) total += v;
        return total;
    }

    static T Average<T>(T[] values) where T : INumber<T> => Sum<T>(values) / T.CreateChecked(values.Length);

    static T Power<T>(T x, int n) where T : IMultiplicativeIdentity<T, T>, IMultiplyOperators<T, T, T>
    {
        T result = T.MultiplicativeIdentity;
        for (int i = 0; i < n; i++) result *= x;
        return result;
    }

    static T Twice<T>(T v) where T : IShape<T> => v + v + T.Unit;

    static TOut Convert<TIn, TOut>(TIn v) where TIn : INumberBase<TIn> where TOut : INumberBase<TOut> => TOut.CreateTruncating(v);

    static void Main()
    {
        Console.WriteLine(Sum<int>([1, 2, 3, 4]));
        Console.WriteLine(Sum<double>([1.5, 2.5]));
        Console.WriteLine(Average(new[] { 1m, 2m, 4m }));
        Console.WriteLine(Power(3, 4));
        Console.WriteLine(Power(1.5, 3));
        Console.WriteLine(Twice(new Length(2)).Size);
        Console.WriteLine(Convert<double, byte>(300.7));
        Console.WriteLine(Convert<int, long>(-5));
        Console.WriteLine(BigInteger.Pow(2, 70));
        Console.WriteLine(Complex.Abs(new Complex(3, 4)));
        Console.WriteLine(T_Max(3, 7));
        Console.WriteLine(int.IsPositive(5) && double.IsNegative(-0.0));
    }

    static T T_Max<T>(T a, T b) where T : IComparisonOperators<T, T, bool> => a > b ? a : b;
}
