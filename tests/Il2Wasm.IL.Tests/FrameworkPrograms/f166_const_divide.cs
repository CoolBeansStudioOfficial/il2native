// Division and remainder of 32-bit numbers by constants (a multiplication and shifts, Lower/ConstDivide.cs): each constant against the same
// operation with a divisor the compiler cannot see (a method that is not inlined), for the numbers that break the magic ones and a seeded run.
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)] static uint DivU(uint a, uint b) => a / b;
    [MethodImpl(MethodImplOptions.NoInlining)] static uint RemU(uint a, uint b) => a % b;
    [MethodImpl(MethodImplOptions.NoInlining)] static int DivS(int a, int b) => a / b;
    [MethodImpl(MethodImplOptions.NoInlining)] static int RemS(int a, int b) => a % b;
    static int bad;
    static void CheckU(uint x, uint d, uint q, uint r) { if (q != DivU(x, d) || r != RemU(x, d)) { if (bad++ < 10) Console.WriteLine("unsigned " + x + " / " + d + ": " + q + " " + r + " want " + DivU(x, d) + " " + RemU(x, d)); } }
    static void CheckS(int x, int d, int q, int r) { if (q != DivS(x, d) || r != RemS(x, d)) { if (bad++ < 10) Console.WriteLine("signed " + x + " / " + d + ": " + q + " " + r + " want " + DivS(x, d) + " " + RemS(x, d)); } }
    static void U(uint x) {
        CheckU(x, 1u, x / 1u, x % 1u);
        CheckU(x, 2u, x / 2u, x % 2u);
        CheckU(x, 3u, x / 3u, x % 3u);
        CheckU(x, 5u, x / 5u, x % 5u);
        CheckU(x, 6u, x / 6u, x % 6u);
        CheckU(x, 7u, x / 7u, x % 7u);
        CheckU(x, 9u, x / 9u, x % 9u);
        CheckU(x, 10u, x / 10u, x % 10u);
        CheckU(x, 11u, x / 11u, x % 11u);
        CheckU(x, 12u, x / 12u, x % 12u);
        CheckU(x, 13u, x / 13u, x % 13u);
        CheckU(x, 25u, x / 25u, x % 25u);
        CheckU(x, 60u, x / 60u, x % 60u);
        CheckU(x, 100u, x / 100u, x % 100u);
        CheckU(x, 125u, x / 125u, x % 125u);
        CheckU(x, 641u, x / 641u, x % 641u);
        CheckU(x, 1000u, x / 1000u, x % 1000u);
        CheckU(x, 1000000u, x / 1000000u, x % 1000000u);
        CheckU(x, 65535u, x / 65535u, x % 65535u);
        CheckU(x, 65537u, x / 65537u, x % 65537u);
        CheckU(x, 2147483647u, x / 2147483647u, x % 2147483647u);
        CheckU(x, 2147483648u, x / 2147483648u, x % 2147483648u);
        CheckU(x, 2147483649u, x / 2147483649u, x % 2147483649u);
        CheckU(x, 4294967294u, x / 4294967294u, x % 4294967294u);
        CheckU(x, 4294967295u, x / 4294967295u, x % 4294967295u);
        CheckU(x, 4u, x / 4u, x % 4u);
        CheckU(x, 8u, x / 8u, x % 8u);
        CheckU(x, 1024u, x / 1024u, x % 1024u);
        CheckU(x, 16384u, x / 16384u, x % 16384u);
    }
    static void S(int x) {
        CheckS(x, 1, x / 1, x % 1);
        CheckS(x, 2, x / 2, x % 2);
        CheckS(x, 3, x / 3, x % 3);
        CheckS(x, 5, x / 5, x % 5);
        CheckS(x, 6, x / 6, x % 6);
        CheckS(x, 7, x / 7, x % 7);
        CheckS(x, 9, x / 9, x % 9);
        CheckS(x, 10, x / 10, x % 10);
        CheckS(x, 11, x / 11, x % 11);
        CheckS(x, 12, x / 12, x % 12);
        CheckS(x, 13, x / 13, x % 13);
        CheckS(x, 25, x / 25, x % 25);
        CheckS(x, 60, x / 60, x % 60);
        CheckS(x, 100, x / 100, x % 100);
        CheckS(x, 125, x / 125, x % 125);
        CheckS(x, 641, x / 641, x % 641);
        CheckS(x, 1000, x / 1000, x % 1000);
        CheckS(x, 1000000, x / 1000000, x % 1000000);
        CheckS(x, 65535, x / 65535, x % 65535);
        CheckS(x, 65537, x / 65537, x % 65537);
        CheckS(x, 2147483647, x / 2147483647, x % 2147483647);
        CheckS(x, (-2), x / (-2), x % (-2));
        CheckS(x, (-3), x / (-3), x % (-3));
        CheckS(x, (-5), x / (-5), x % (-5));
        CheckS(x, (-7), x / (-7), x % (-7));
        CheckS(x, (-10), x / (-10), x % (-10));
        CheckS(x, (-100), x / (-100), x % (-100));
        CheckS(x, (-641), x / (-641), x % (-641));
        CheckS(x, (-1000), x / (-1000), x % (-1000));
        CheckS(x, (-65537), x / (-65537), x % (-65537));
        CheckS(x, (-2147483647), x / (-2147483647), x % (-2147483647));
        CheckS(x, 4, x / 4, x % 4);
        CheckS(x, 8, x / 8, x % 8);
        CheckS(x, 1024, x / 1024, x % 1024);
        CheckS(x, 1073741824, x / 1073741824, x % 1073741824);
    }
    static void Main()
    {
        uint[] edge = { 0, 1, 2, 3, 9, 10, 11, 99, 100, 101, 0x7fffffff, 0x80000000, 0x80000001, 0xfffffffe, 0xffffffff, 65535, 65536, 65537 };
        foreach (var e in edge) { U(e); S((int)e); S(-(int)e); }
        uint s = 12345;
        for (int i = 0; i < 20000; i++) { s = s * 1664525u + 1013904223u; U(s); S((int)s); S((int)(s >> 8)); S(-(int)(s >> 16)); }
        Console.WriteLine(bad == 0 ? "ok" : "bad " + bad);
    }
}
