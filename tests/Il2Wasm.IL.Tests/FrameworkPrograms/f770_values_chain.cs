// Values (docs/design/SHIFT-6.md 6.3, tests 770-771): a return through a chain of nine calls, each with an effect (so no
// call is pure and folded on its own). The whole-program engine carries the constant through the return cells, so the
// error path behind the check (FailA) is never reached. Its twin, B, has a return that depends on the input, so FailB is
// kept and taken, as in .NET.
using System;

static class Program
{
    static int s_calls;
    static int s_len;

    static int A0() { s_calls++; return 5; }
    static int A1() { s_calls++; return A0(); }
    static int A2() { s_calls++; return A1(); }
    static int A3() { s_calls++; return A2(); }
    static int A4() { s_calls++; return A3(); }
    static int A5() { s_calls++; return A4(); }
    static int A6() { s_calls++; return A5(); }
    static int A7() { s_calls++; return A6(); }
    static int A8() { s_calls++; return A7(); }
    static void FailA(int v) => throw new InvalidOperationException("A was " + v);

    static int B0() { s_calls++; return s_len + 1; }
    static int B1() { s_calls++; return B0(); }
    static int B2() { s_calls++; return B1(); }
    static int B3() { s_calls++; return B2(); }
    static int B4() { s_calls++; return B3(); }
    static int B5() { s_calls++; return B4(); }
    static int B6() { s_calls++; return B5(); }
    static int B7() { s_calls++; return B6(); }
    static int B8() { s_calls++; return B7(); }
    static void FailB(int v) => throw new InvalidOperationException("B was " + v);

    static void Main(string[] args)
    {
        s_len = args.Length;
        int a = A8();
        if (a != 5) FailA(a);
        Console.WriteLine("A " + a);
        try
        {
            int b = B8();
            if (b > 0) FailB(b);
            Console.WriteLine("B " + b);
        }
        catch (InvalidOperationException e) { Console.WriteLine("caught: " + e.Message); }
        Console.WriteLine("calls " + s_calls);
    }
}
