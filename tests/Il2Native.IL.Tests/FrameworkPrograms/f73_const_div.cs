// Division and remainder by a constant divisor are one instruction (no helper call) unless the divisor is zero or -1:
// those keep DivideByZeroException and the overflow of MinValue / -1. IL2NATIVE_NO_CONST_DIV=1: always the helper.
// IL2NATIVE_CONST_DIV_BREAK=1 (-1 taken as safe too) loses the overflow of MinValue / -1; IL2NATIVE_MAGIC_DIV_BREAK=1 (the
// signed magic-number quotient without its round-toward-zero fix-up) gets negative quotients one too small.
using System;
using System.Runtime.CompilerServices;

static class Program
{
    static string Try(Func<string> f)
    {
        try { return f(); }
        catch (DivideByZeroException) { return "DivideByZero"; }
        catch (OverflowException) { return "Overflow"; }
        catch (Exception e) { return e.GetType().Name; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)] static int D7(int x) => x / 7;
    [MethodImpl(MethodImplOptions.NoInlining)] static int R7(int x) => x % 7;
    [MethodImpl(MethodImplOptions.NoInlining)] static int DM3(int x) => x / -3;
    [MethodImpl(MethodImplOptions.NoInlining)] static int RM3(int x) => x % -3;
    [MethodImpl(MethodImplOptions.NoInlining)] static int DM1(int x) => x / -1;
    [MethodImpl(MethodImplOptions.NoInlining)] static int RM1(int x) => x % -1;
    [MethodImpl(MethodImplOptions.NoInlining)] static uint UD10(uint x) => x / 10;
    [MethodImpl(MethodImplOptions.NoInlining)] static uint UR10(uint x) => x % 10;
    [MethodImpl(MethodImplOptions.NoInlining)] static uint UDMax(uint x) => x / uint.MaxValue;
    [MethodImpl(MethodImplOptions.NoInlining)] static long LD1000(long x) => x / 1000;
    [MethodImpl(MethodImplOptions.NoInlining)] static long LR1000(long x) => x % 1000;
    [MethodImpl(MethodImplOptions.NoInlining)] static long LDM1(long x) => x / -1;
    [MethodImpl(MethodImplOptions.NoInlining)] static ulong ULD(ulong x) => x / 3000000000UL;
    [MethodImpl(MethodImplOptions.NoInlining)] static ulong ULR(ulong x) => x % 3000000000UL;
    [MethodImpl(MethodImplOptions.NoInlining)] static int Zero(int x) { int z = 0; return x / z; }
    [MethodImpl(MethodImplOptions.NoInlining)] static int ZeroR(int x) { const int z = 0; return x % (z + 0 * x); }

    static int Main()
    {
        int[] xs = { 0, 1, -1, 6, 7, 8, -7, -8, 100, int.MaxValue, int.MinValue, int.MinValue + 1 };
        foreach (var x in xs)
            Console.WriteLine($"{x}: {D7(x)} {R7(x)} {DM3(x)} {RM3(x)} {Try(() => DM1(x).ToString())} {Try(() => RM1(x).ToString())} {UD10((uint)x)} {UR10((uint)x)} {UDMax((uint)x)}");
        long[] ls = { 0, 1, -1, 999, 1000, -1001, long.MaxValue, long.MinValue, long.MinValue + 1 };
        foreach (var x in ls)
            Console.WriteLine($"{x}: {LD1000(x)} {LR1000(x)} {Try(() => LDM1(x).ToString())} {ULD((ulong)x)} {ULR((ulong)x)}");
        Console.WriteLine(Try(() => Zero(5).ToString()) + " " + Try(() => ZeroR(5).ToString()));
        return 0;
    }
}
