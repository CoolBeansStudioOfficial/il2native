namespace Canopy;

/// <summary>Arithmetic that has a result for every input.</summary>
public static class Arithmetic
{
    /// <summary>The quotient, or <paramref name="ifZero"/> when the divisor is zero. The smallest value divided by -1 is itself.</summary>
    public static int Divide(int value, int divisor, int ifZero) =>
        divisor == 0 ? ifZero : divisor == -1 ? unchecked(-value) : value / divisor;

    /// <summary>The remainder, or <paramref name="ifZero"/> when the divisor is zero.</summary>
    public static int Remainder(int value, int divisor, int ifZero) =>
        divisor == 0 ? ifZero : divisor == -1 ? 0 : value % divisor;

    /// <summary>The sum, or the nearest value the type can hold.</summary>
    public static int AddSaturating(int left, int right)
    {
        var sum = unchecked(left + right);
        return ((left ^ sum) & (right ^ sum)) < 0 ? left < 0 ? int.MinValue : int.MaxValue : sum;
    }

    /// <summary>The difference, or the nearest value the type can hold.</summary>
    public static int SubtractSaturating(int left, int right)
    {
        var difference = unchecked(left - right);
        return ((left ^ right) & (left ^ difference)) < 0 ? left < 0 ? int.MinValue : int.MaxValue : difference;
    }

    /// <summary>The quotient, or <paramref name="ifZero"/> when the divisor is zero.</summary>
    public static uint Divide(uint value, uint divisor, uint ifZero) =>
        divisor == 0 ? ifZero : value / divisor;

    /// <summary>The remainder, or <paramref name="ifZero"/> when the divisor is zero.</summary>
    public static uint Remainder(uint value, uint divisor, uint ifZero) =>
        divisor == 0 ? ifZero : value % divisor;

    /// <summary>The sum, or the nearest value the type can hold.</summary>
    public static uint AddSaturating(uint left, uint right)
    {
        var sum = unchecked(left + right);
        return sum < left ? uint.MaxValue : sum;
    }

    /// <summary>The difference, or the nearest value the type can hold.</summary>
    public static uint SubtractSaturating(uint left, uint right)
    {
        var difference = unchecked(left - right);
        return right > left ? 0 : difference;
    }

    /// <summary>The quotient, or <paramref name="ifZero"/> when the divisor is zero. The smallest value divided by -1 is itself.</summary>
    public static long Divide(long value, long divisor, long ifZero) =>
        divisor == 0 ? ifZero : divisor == -1 ? unchecked(-value) : value / divisor;

    /// <summary>The remainder, or <paramref name="ifZero"/> when the divisor is zero.</summary>
    public static long Remainder(long value, long divisor, long ifZero) =>
        divisor == 0 ? ifZero : divisor == -1 ? 0 : value % divisor;

    /// <summary>The sum, or the nearest value the type can hold.</summary>
    public static long AddSaturating(long left, long right)
    {
        var sum = unchecked(left + right);
        return ((left ^ sum) & (right ^ sum)) < 0 ? left < 0 ? long.MinValue : long.MaxValue : sum;
    }

    /// <summary>The difference, or the nearest value the type can hold.</summary>
    public static long SubtractSaturating(long left, long right)
    {
        var difference = unchecked(left - right);
        return ((left ^ right) & (left ^ difference)) < 0 ? left < 0 ? long.MinValue : long.MaxValue : difference;
    }

    /// <summary>The quotient, or <paramref name="ifZero"/> when the divisor is zero.</summary>
    public static ulong Divide(ulong value, ulong divisor, ulong ifZero) =>
        divisor == 0 ? ifZero : value / divisor;

    /// <summary>The remainder, or <paramref name="ifZero"/> when the divisor is zero.</summary>
    public static ulong Remainder(ulong value, ulong divisor, ulong ifZero) =>
        divisor == 0 ? ifZero : value % divisor;

    /// <summary>The sum, or the nearest value the type can hold.</summary>
    public static ulong AddSaturating(ulong left, ulong right)
    {
        var sum = unchecked(left + right);
        return sum < left ? ulong.MaxValue : sum;
    }

    /// <summary>The difference, or the nearest value the type can hold.</summary>
    public static ulong SubtractSaturating(ulong left, ulong right)
    {
        var difference = unchecked(left - right);
        return right > left ? 0 : difference;
    }
}
