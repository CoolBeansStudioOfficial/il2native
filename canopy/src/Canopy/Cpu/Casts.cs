using System.ComponentModel;

namespace Canopy.Cpu;

/// <summary>
/// Conversions between numbers with a fraction and whole ones, as .NET makes them: out of range is the nearest number there is,
/// NaN is 0, and a <see cref="float"/> is rounded from a <see cref="long"/> once. A smaller type takes the low bits of
/// <see cref="ToInt32"/>. .NET in a browser does not do this by itself, because Mono's interpreter neither saturates nor rounds
/// only once, so there they are made here. Elsewhere <see cref="OperatingSystem.IsBrowser"/> is a constant, and each is the
/// plain conversion. A <see cref="float"/> goes through them as the same <see cref="double"/>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class Casts
{
    public static int ToInt32(double value) =>
        !OperatingSystem.IsBrowser() ? (int)value
        : value >= int.MaxValue ? int.MaxValue : value <= int.MinValue ? int.MinValue : double.IsNaN(value) ? 0 : (int)value;

    public static uint ToUInt32(double value) =>
        !OperatingSystem.IsBrowser() ? (uint)value : value >= uint.MaxValue ? uint.MaxValue : value > 0 ? (uint)value : 0;

    // The largest number of 64 bits is not a double: the one that it rounds to is already out of range.

    public static long ToInt64(double value) =>
        !OperatingSystem.IsBrowser() ? (long)value
        : value >= long.MaxValue ? long.MaxValue : value <= long.MinValue ? long.MinValue : double.IsNaN(value) ? 0 : (long)value;

    public static ulong ToUInt64(double value) =>
        !OperatingSystem.IsBrowser() ? (ulong)value : value >= ulong.MaxValue ? ulong.MaxValue : value > 0 ? (ulong)value : 0;

    public static float ToSingle(long value) =>
        !OperatingSystem.IsBrowser() ? value : value < 0 ? -Rounded(unchecked((ulong)-value)) : Rounded((ulong)value);

    public static float ToSingle(ulong value) => !OperatingSystem.IsBrowser() ? value : Rounded(value);

    /// <summary>
    /// A double holds 53 bits exactly. Of a longer number the 11 lowest are left out, and the lowest that stays says whether any of
    /// them was set, which is all that rounding to the 24 bits of a float needs to know of them.
    /// </summary>
    static float Rounded(ulong value) =>
        value < 1UL << 53 ? (float)(double)value : (float)((double)((value >> 11) | ((value & 0x7FF) == 0 ? 0UL : 1UL)) * 2048);
}
