// A method whose IL .NET refuses compiles to a body that throws .NET's exception when it is called, and the rest of the
// program runs (Lower/ThrowingBodies.cs, IL2NATIVE_NO_THROWING_BODIES fails the compile instead): a vararg call, which
// .NET on Unix refuses with InvalidProgramException (on Windows it runs the call, so the Unix output is the expected one)
// (dotnet/runtime src/tests Interop/DisabledRuntimeMarshalling, whose assembly has a vararg P/Invoke call)
// oracle: unix
// unix-out: before\n
// unix-out: InvalidProgramException: Vararg calling convention not supported.\n
// unix-out: again: InvalidProgramException\n
// unix-out: after 6\n
using System;
using System.Runtime.CompilerServices;

static class P
{
    static int Sum(__arglist)
    {
        var it = new ArgIterator(__arglist);
        int s = 0;
        while (it.GetRemainingCount() > 0) s += __refvalue(it.GetNextArg(), int);
        return s;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Va() => Console.WriteLine(Sum(__arglist(1, 2, 3)));

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Plain(int a, int b, int c) => a + b + c;

    static void Main()
    {
        Console.WriteLine("before");
        try { Va(); } catch (Exception e) { Console.WriteLine(e.GetType().Name + ": " + e.Message); }
        try { Va(); } catch (InvalidProgramException e) { Console.WriteLine("again: " + e.GetType().Name); }
        Console.WriteLine("after " + Plain(1, 2, 3));
    }
}
