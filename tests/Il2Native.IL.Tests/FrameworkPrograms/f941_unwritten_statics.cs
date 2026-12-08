// Program facts (Reach): a static field no reached code writes reads as its default; a store, or its address taken
// (ref s_count, Interlocked on it), is a write, after which the reads stay.
// IL2NATIVE_UNWRITTEN_STATICS_BREAK=1 (the rule broken: a taken address is not a write) folds the reads of a static
// written only through its address to 0: the module no longer runs as .NET does.
using System;
using System.Runtime.CompilerServices;
using System.Threading;

static class P
{
    static int s_count;
    static long s_total;
    static int s_never;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Bump(ref int x) => x += 2;

    static void Main(string[] args)
    {
        for (int i = 0; i < 3 + args.Length; i++) { Interlocked.Increment(ref s_count); Interlocked.Add(ref s_total, 10); }
        Bump(ref s_count);
        Console.WriteLine("count " + (s_count == 0 ? "zero" : s_count.ToString()));
        Console.WriteLine("total " + (s_total == 0 ? "zero" : s_total.ToString()));
        Console.WriteLine("never " + (s_never == 0 ? "zero" : "set"));
    }
}
