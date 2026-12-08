// Array accesses the compiler proves in range lose their null and bounds checks (Ir/BoundsFacts.cs): a loop counter
// below the array's own length, an unsigned guard, a new array of constant length. Every access it cannot prove must
// still throw where .NET throws: a counter that starts below zero, steps by two, runs to <= Length, indexes another
// array, or an array that is not the one the loop's test read. IL2NATIVE_NO_BOUNDS_FACTS=1: every access keeps its checks.
using System;
using System.Runtime.CompilerServices;

static class Program
{
    static string Try(Func<long> f)
    {
        try { return f().ToString(); }
        catch (IndexOutOfRangeException) { return "IndexOutOfRange"; }
        catch (NullReferenceException) { return "NullReference"; }
        catch (Exception e) { return e.GetType().Name; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Sum(int[] a) { long s = 0; for (int i = 0; i < a.Length; i++) s += a[i]; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Fill(int[] a) { for (int i = 0; i < a.Length; i++) a[i] = i * 3; long s = 0; foreach (var x in a) s += x; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Nested(double[] a) { double s = 0; for (int i = 0; i < a.Length; i++) for (int j = 0; j < a.Length; j++) if (i != j) s += a[i] * a[j]; return (long)s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Constant() { var a = new int[8]; for (int i = 0; i < 8; i++) a[i] = i; long s = a.Length; for (int i = 0; i < a.Length; i++) s += a[i]; return s + a[7]; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ConstantLong() { var a = new int[8]; for (int i = 0; i < 9; i++) a[i] = i; return a[0]; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Guarded(int[] a, int i) { if ((uint)i < (uint)a.Length) return a[i]; return -1; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long GuardedSigned(int[] a, int i) { if (i >= 0 && i < a.Length) return a[i]; return -2; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long GuardedHalf(int[] a, int i) { if (i < a.Length) return a[i]; return -3; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ToLength(int[] a) { long s = 0; for (int i = 0; i <= a.Length; i++) s += a[i]; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long FromBelow(int[] a) { long s = 0; for (int i = -1; i < a.Length; i++) s += a[i]; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long ByTwo(int[] a) { long s = 0; for (int i = 0; i < a.Length; i += 2) s += a[i] + a[i + 1]; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Other(int[] a, int[] b) { long s = 0; for (int i = 0; i < a.Length; i++) s += b[i]; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Replaced(int[] a, int[] b) { long s = 0; for (int i = 0; i < a.Length; i++) { s += a[i]; a = b; } return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Down(int[] a) { long s = 0; for (int i = a.Length - 1; i >= 0; i--) s += a[i] * (i + 1); return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long DownPast(int[] a) { long s = 0; for (int i = a.Length - 1; i >= -1; i--) s += a[i]; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Changed(int[] a) { long s = 0; for (int i = 0; i < a.Length; i++) { s += a[i]; i += 3; s += a[i]; } return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Previous(int[] a) { long s = 0; for (int i = 0; i < a.Length; i++) s += a[i] + (i > 0 ? a[i - 1] : 0); return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long NextOne(int[] a) { long s = 0; for (int i = 0; i < a.Length; i++) s += a[i] + a[i + 1]; return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Struct(P[] a) { long s = 0; for (int i = 0; i < a.Length; i++) { s += a[i].X; a[i].X += 1; } return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Refs(string[] a) { long s = 0; for (int i = 0; i < a.Length; i++) { s += a[i].Length; a[i] = a[i] + "x"; } return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Bytes(byte[] a) { long s = 0; for (int i = 0; i < a.Length; i++) { a[i] = (byte)(i * 7); s += a[i]; } return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Address(int[] a) { long s = 0; for (int i = 0; i < a.Length; i++) { ref int r = ref a[i]; r += 2; s += r; } return s; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Counted(int n) { var a = new long[n]; for (int i = 0; i < n; i++) a[i] = i; return a[n - 1]; }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Negative() { int n = -1; try { var a = new int[n]; return a.Length; } catch (OverflowException) { return -9; } }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Unreachable(int[] a) { long s = 0; for (int i = 0; i < a.Length; i++) { if (i > 100) s += a[i + 1000]; s += a[i]; } return s; }

    struct P { public int X; }

    static int[] Make(int n) { var a = new int[n]; for (int i = 0; i < n; i++) a[i] = i * i + 1; return a; }

    static int Main()
    {
        var a5 = Make(5);
        var a0 = Make(0);
        var a1 = Make(1);
        var a9 = Make(9);
        Console.WriteLine("sum " + Try(() => Sum(a5)) + " " + Try(() => Sum(a0)) + " " + Try(() => Sum(null!)));
        Console.WriteLine("fill " + Try(() => Fill(Make(6))) + " " + Try(() => Fill(a0)));
        Console.WriteLine("nested " + Try(() => Nested(new double[] { 1, 2, 3, 4.5 })) + " " + Try(() => Nested(new double[0])));
        Console.WriteLine("constant " + Try(Constant) + " " + Try(ConstantLong));
        Console.WriteLine("guarded " + Try(() => Guarded(a5, 2)) + " " + Try(() => Guarded(a5, 5)) + " " + Try(() => Guarded(a5, -1)) + " " + Try(() => Guarded(null!, 0)));
        Console.WriteLine("signed " + Try(() => GuardedSigned(a5, 4)) + " " + Try(() => GuardedSigned(a5, -4)) + " " + Try(() => GuardedSigned(a5, 7)));
        Console.WriteLine("half " + Try(() => GuardedHalf(a5, 4)) + " " + Try(() => GuardedHalf(a5, -4)) + " " + Try(() => GuardedHalf(a5, 7)));
        Console.WriteLine("tolength " + Try(() => ToLength(a5)) + " " + Try(() => ToLength(a0)));
        Console.WriteLine("below " + Try(() => FromBelow(a5)) + " " + Try(() => FromBelow(a0)));
        Console.WriteLine("bytwo " + Try(() => ByTwo(a9)) + " " + Try(() => ByTwo(Make(8))));
        Console.WriteLine("other " + Try(() => Other(a5, a9)) + " " + Try(() => Other(a9, a5)));
        Console.WriteLine("replaced " + Try(() => Replaced(a5, a9)) + " " + Try(() => Replaced(a9, a1)) + " " + Try(() => Replaced(a9, a0)));
        Console.WriteLine("down " + Try(() => Down(a5)) + " " + Try(() => Down(a0)) + " " + Try(() => DownPast(a5)));
        Console.WriteLine("changed " + Try(() => Changed(Make(12))) + " " + Try(() => Changed(Make(10))));
        Console.WriteLine("previous " + Try(() => Previous(a5)) + " " + Try(() => NextOne(a5)) + " " + Try(() => NextOne(a1)));
        var ps = new P[4]; for (int i = 0; i < ps.Length; i++) ps[i].X = i * 10;
        Console.WriteLine("struct " + Try(() => Struct(ps)) + " " + Try(() => Struct(ps)));
        var ss = new[] { "a", "bb", "ccc" };
        Console.WriteLine("refs " + Try(() => Refs(ss)) + " " + Try(() => Refs(ss)) + " " + string.Join(",", ss));
        Console.WriteLine("bytes " + Try(() => Bytes(new byte[40])) + " " + Try(() => Bytes(new byte[0])));
        Console.WriteLine("address " + Try(() => Address(Make(7))) + " " + Try(() => Address(null!)));
        Console.WriteLine("counted " + Try(() => Counted(5)) + " " + Try(() => Counted(0)) + " " + Try(Negative));
        Console.WriteLine("unreachable " + Try(() => Unreachable(a5)) + " " + Try(() => Unreachable(Make(200))));
        return 0;
    }
}
