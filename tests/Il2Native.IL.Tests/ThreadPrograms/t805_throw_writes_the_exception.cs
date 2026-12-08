// A throw runs Rt.OnThrow (a call lowering adds at every throw, which no summary names): it writes the exception's trace and throw
// site (Exception._fullTrace, _stackTraceString, _throwDepth, _throwSite). A method that reads an exception's StackTrace, lets a callee
// throw and catch that same exception, and reads it again sees the trace in .NET. A compiler that took the second read for the first
// (no write of the fields between: the callee's own effects, which lack OnThrow's) would print the empty trace twice.
using System;

static class Program
{
    static int ThrowAndCatch(Exception e)
    {
        try { throw e; }
        catch (Exception) { return 1; }
    }

    static string Describe(Exception e)
    {
        string? before = e.StackTrace;
        int r = ThrowAndCatch(e);
        string? after = e.StackTrace;
        return (before == null ? "no trace" : "trace") + " -> " + (after == null ? "no trace" : after.Contains("ThrowAndCatch") ? "trace from ThrowAndCatch" : "trace") + " " + r;
    }

    static void Main()
    {
        var e = new InvalidOperationException("boom");
        Console.WriteLine(Describe(e));
        Console.WriteLine(e.TargetSite?.Name ?? "no site");
    }
}
