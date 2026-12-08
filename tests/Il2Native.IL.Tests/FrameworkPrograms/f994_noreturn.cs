// Calls that never come back (Opt/NoReturn.cs): a function no path of which returns ends its callers' blocks after the
// call with `unreachable`. Check throws on one path only, so its calls are ordinary ones and the code after them runs.
// IL2NATIVE_NORETURN_BREAK=1 (the rule broken: a function some path of which throws taken as never returning) cuts the
// code after Check(5): the run stops at `unreachable`.
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Check(int x)
    {
        if (x < 0) throw new ArgumentException("negative: " + x);
    }

    static void Main()
    {
        Check(5);
        Console.WriteLine("after 5");
        try { Check(-1); Console.WriteLine("not here"); }
        catch (ArgumentException e) { Console.WriteLine(e.Message); }
    }
}
