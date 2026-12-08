// The back end's locals (Wasm/LowStructure.cs, LowStructure.Locals.cs, Locals.cs): values left on the operand stack for their
// one use, slots and locals shared by values whose lives do not overlap, parameters reused as locals, and locals whose value
// goes straight to its one read. Each function here keeps several values live at once across calls, loops and a catch, and
// reads parameters after locals of the same type were written, so any two that shared a local while both were live, or a
// value read from the stack where it was not, would print other numbers.
// IL2NATIVE_SHARE_LOCALS_BREAK=1, IL2NATIVE_COALESCE_BREAK=1 (each pass's interference test left out),
// IL2NATIVE_LOCALS_BREAK=1 (a value sent to its next read on the stack though read again later),
// IL2NATIVE_PARAM_REUSE_BREAK=1 (a local joins a parameter still live) each change the numbers, and
// IL2NATIVE_STACKIFY_BREAK=1 (an operand from a local pushed after the ones left on the stack above it) swaps operands.
using System;
using System.Runtime.CompilerServices;

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static int Id(int x) => x;
    [MethodImpl(MethodImplOptions.NoInlining)] static long IdL(long x) => x;
    [MethodImpl(MethodImplOptions.NoInlining)] static void Maybe(int x) { if (x == 13) throw new InvalidOperationException("13"); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Mix(int a, int b, int c, long d)
    {
        int x = Id(a * 3), y = Id(b + 7), z = Id(c - 2);
        long w = IdL(d * 5);
        int t = x + y;
        int u = Id(t * z);
        long v = w + u;
        // (the parameters read after locals of their types were written)
        return v * 1000 + a * 100 + b * 10 + c + (d & 7) + x - y + z;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static long Loop(int n, int k)
    {
        long sum = 0;
        int prev = Id(1), cur = Id(1);
        for (int i = 0; i < n; i++)
        {
            int next = Id(prev + cur);
            int sq = Id(i * i);
            sum += next * 3 + sq - k;
            prev = cur;
            cur = next % 1000;
        }
        return sum + prev * 7 + cur * 11 + n * 13 + k;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Catch(int a, int b)
    {
        int before = Id(a + b);
        int during = 0;
        try
        {
            during = Id(a * b);
            Maybe(a);
            during += Id(5);
        }
        catch (InvalidOperationException)
        {
            during -= before;
        }
        int after = Id(during * 2);
        return before * 10000 + during * 100 + after + a - b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Twice(int a, int b)
    {
        int s = Id(a) + Id(b);
        // (s read twice in one expression, and again after a call)
        int r = s * s + Id(s);
        return r + s;
    }

    // (the first parameter is never read: a local that holds its zero from the entry must not share it)
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Unread(int unused, int n)
    {
        int s = 0, c = 0;
        for (int i = 0; i < n; i++) { s += Id(i); if (s > 20) c++; }
        return s * 100 + c;
    }

    static int Main()
    {
        Console.WriteLine(Mix(1, 2, 3, 4) + " " + Mix(-5, 9, 100, 123456789));
        Console.WriteLine(Loop(10, 3) + " " + Loop(40, -2));
        Console.WriteLine(Catch(4, 5) + " " + Catch(13, 2));
        Console.WriteLine(Unread(999, 8) + " " + Unread(-5, 3));
        Console.WriteLine(Twice(3, 4) + " " + Twice(-7, 2));
        return 0;
    }
}
