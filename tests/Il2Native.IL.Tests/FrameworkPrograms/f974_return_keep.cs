// Return keep (Memory/Plan.cs, Rt.ReturnKeepers): a method that returns a span over an array only it holds hands the
// array to its caller in a keeper (Hold before the return, Take after the call), so the array lives while the span is
// used.
// IL2NATIVE_RETURN_KEEP_BREAK=1 (the rule broken: no method taken to hand a keeper) lets the array go at the return:
// the caller's span points into freed memory (the checked build traps on it; the shipped build reads it).
// IL2NATIVE_KEEP_BODY_BREAK=1 (Plan.BodyMayKeep broken: every body read as returning no address into an object only it
// holds) does the same, and so does IL2NATIVE_KEEP_MOVE_BREAK=1 (the function's own count, moved into the keeper by
// HoldFrom, let go before it too).
using System;
using System.Runtime.CompilerServices;

static class P
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Span<char> Make(string s)
    {
        var a = s.ToCharArray();
        return a;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static string Use(string s)
    {
        Span<char> sp = Make(s);
        var junk = new char[8][];
        for (int j = 0; j < junk.Length; j++) junk[j] = "junk-junk-junk".ToCharArray();
        sp[0] = '*';
        return new string(sp) + " / " + new string(junk[3]);
    }

    static void Main(string[] args)
    {
        for (int i = 0; i < 3; i++) Console.WriteLine(Use("value-number-" + (i + args.Length)));
    }
}
