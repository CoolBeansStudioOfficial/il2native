// 64-bit division and remainder by constants (four 32 by 32 products and shifts, Lower/ConstDivide.cs): each constant against the same
// operation with a divisor the compiler cannot see (a method that is not inlined), for the numbers that break the magic ones and a seeded run.
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)] static ulong DivU(ulong a, ulong b) => a / b;
    [MethodImpl(MethodImplOptions.NoInlining)] static ulong RemU(ulong a, ulong b) => a % b;
    [MethodImpl(MethodImplOptions.NoInlining)] static long DivS(long a, long b) => a / b;
    [MethodImpl(MethodImplOptions.NoInlining)] static long RemS(long a, long b) => a % b;
    static int bad;
    static void CheckU(ulong x, ulong d, ulong q, ulong r) { if (q != DivU(x, d) || r != RemU(x, d)) { if (bad++ < 10) Console.WriteLine("unsigned " + x + " / " + d + ": " + q + " " + r + " want " + DivU(x, d) + " " + RemU(x, d)); } }
    static void CheckS(long x, long d, long q, long r) { if (q != DivS(x, d) || r != RemS(x, d)) { if (bad++ < 10) Console.WriteLine("signed " + x + " / " + d + ": " + q + " " + r + " want " + DivS(x, d) + " " + RemS(x, d)); } }
    static void U(ulong x) {
        CheckU(x, 1UL, x / 1UL, x % 1UL);
        CheckU(x, 2UL, x / 2UL, x % 2UL);
        CheckU(x, 3UL, x / 3UL, x % 3UL);
        CheckU(x, 5UL, x / 5UL, x % 5UL);
        CheckU(x, 6UL, x / 6UL, x % 6UL);
        CheckU(x, 7UL, x / 7UL, x % 7UL);
        CheckU(x, 9UL, x / 9UL, x % 9UL);
        CheckU(x, 10UL, x / 10UL, x % 10UL);
        CheckU(x, 11UL, x / 11UL, x % 11UL);
        CheckU(x, 12UL, x / 12UL, x % 12UL);
        CheckU(x, 13UL, x / 13UL, x % 13UL);
        CheckU(x, 25UL, x / 25UL, x % 25UL);
        CheckU(x, 60UL, x / 60UL, x % 60UL);
        CheckU(x, 100UL, x / 100UL, x % 100UL);
        CheckU(x, 125UL, x / 125UL, x % 125UL);
        CheckU(x, 641UL, x / 641UL, x % 641UL);
        CheckU(x, 1000UL, x / 1000UL, x % 1000UL);
        CheckU(x, 1000000UL, x / 1000000UL, x % 1000000UL);
        CheckU(x, 10000000000UL, x / 10000000000UL, x % 10000000000UL);
        CheckU(x, 1000000000000000000UL, x / 1000000000000000000UL, x % 1000000000000000000UL);
        CheckU(x, 10000000000000000000UL, x / 10000000000000000000UL, x % 10000000000000000000UL);
        CheckU(x, 65537UL, x / 65537UL, x % 65537UL);
        CheckU(x, 2147483647UL, x / 2147483647UL, x % 2147483647UL);
        CheckU(x, 2147483648UL, x / 2147483648UL, x % 2147483648UL);
        CheckU(x, 4294967295UL, x / 4294967295UL, x % 4294967295UL);
        CheckU(x, 4294967297UL, x / 4294967297UL, x % 4294967297UL);
        CheckU(x, 9223372036854775807UL, x / 9223372036854775807UL, x % 9223372036854775807UL);
        CheckU(x, 9223372036854775808UL, x / 9223372036854775808UL, x % 9223372036854775808UL);
        CheckU(x, 9223372036854775809UL, x / 9223372036854775809UL, x % 9223372036854775809UL);
        CheckU(x, 18446744073709551614UL, x / 18446744073709551614UL, x % 18446744073709551614UL);
        CheckU(x, 18446744073709551615UL, x / 18446744073709551615UL, x % 18446744073709551615UL);
        CheckU(x, 4UL, x / 4UL, x % 4UL);
        CheckU(x, 8UL, x / 8UL, x % 8UL);
        CheckU(x, 1024UL, x / 1024UL, x % 1024UL);
        CheckU(x, 1099511627776UL, x / 1099511627776UL, x % 1099511627776UL);
    }
    static void S(long x) {
        CheckS(x, 1L, x / 1L, x % 1L);
        CheckS(x, 2L, x / 2L, x % 2L);
        CheckS(x, 3L, x / 3L, x % 3L);
        CheckS(x, 5L, x / 5L, x % 5L);
        CheckS(x, 6L, x / 6L, x % 6L);
        CheckS(x, 7L, x / 7L, x % 7L);
        CheckS(x, 9L, x / 9L, x % 9L);
        CheckS(x, 10L, x / 10L, x % 10L);
        CheckS(x, 11L, x / 11L, x % 11L);
        CheckS(x, 12L, x / 12L, x % 12L);
        CheckS(x, 13L, x / 13L, x % 13L);
        CheckS(x, 25L, x / 25L, x % 25L);
        CheckS(x, 60L, x / 60L, x % 60L);
        CheckS(x, 100L, x / 100L, x % 100L);
        CheckS(x, 125L, x / 125L, x % 125L);
        CheckS(x, 641L, x / 641L, x % 641L);
        CheckS(x, 1000L, x / 1000L, x % 1000L);
        CheckS(x, 1000000L, x / 1000000L, x % 1000000L);
        CheckS(x, 10000000000L, x / 10000000000L, x % 10000000000L);
        CheckS(x, 1000000000000000000L, x / 1000000000000000000L, x % 1000000000000000000L);
        CheckS(x, 65537L, x / 65537L, x % 65537L);
        CheckS(x, 2147483647L, x / 2147483647L, x % 2147483647L);
        CheckS(x, 4294967296L, x / 4294967296L, x % 4294967296L);
        CheckS(x, 9223372036854775807L, x / 9223372036854775807L, x % 9223372036854775807L);
        CheckS(x, (-2L), x / (-2L), x % (-2L));
        CheckS(x, (-3L), x / (-3L), x % (-3L));
        CheckS(x, (-5L), x / (-5L), x % (-5L));
        CheckS(x, (-7L), x / (-7L), x % (-7L));
        CheckS(x, (-10L), x / (-10L), x % (-10L));
        CheckS(x, (-100L), x / (-100L), x % (-100L));
        CheckS(x, (-641L), x / (-641L), x % (-641L));
        CheckS(x, (-1000L), x / (-1000L), x % (-1000L));
        CheckS(x, (-10000000000L), x / (-10000000000L), x % (-10000000000L));
        CheckS(x, (-9223372036854775807L), x / (-9223372036854775807L), x % (-9223372036854775807L));
        CheckS(x, 4L, x / 4L, x % 4L);
        CheckS(x, 8L, x / 8L, x % 8L);
        CheckS(x, 1024L, x / 1024L, x % 1024L);
        CheckS(x, 1099511627776L, x / 1099511627776L, x % 1099511627776L);
        CheckS(x, 4611686018427387904L, x / 4611686018427387904L, x % 4611686018427387904L);
    }
    static void Main()
    {
        ulong[] edge = { 0, 1, 2, 3, 9, 10, 11, 99, 100, 101, 0x7fffffff, 0x80000000, 0x80000001, 0xffffffff, 0x100000000, 0x100000001, 0x7fffffffffffffff, 0x8000000000000000, 0x8000000000000001, 0xfffffffffffffffe, 0xffffffffffffffff, 10000000000000000000 };
        foreach (var e in edge) { U(e); S((long)e); S(-(long)e); }
        ulong s = 12345;
        for (int i = 0; i < 20000; i++) { s = s * 6364136223846793005UL + 1442695040888963407UL; U(s); S((long)s); S((long)(s >> 8)); S(-(long)(s >> 16)); U(s >> 20); }
        Console.WriteLine(bad == 0 ? "ok" : "bad " + bad);
    }
}
