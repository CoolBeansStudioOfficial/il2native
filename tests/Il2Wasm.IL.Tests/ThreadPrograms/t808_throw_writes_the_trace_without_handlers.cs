// Class 1 of the lowering calls' hidden effects (backlog 162817, design-lead-3 224417), with no first-chance handler: a throw runs
// Rt.OnThrow, which writes the exception's trace (Exception._fullTrace, _stackTraceString) and site; no summary has that write unless
// the program can add a first-chance handler (Summary.Edges' throw edges). An exception's StackTrace is read before the throw and after
// it: in the method that throws and catches, in a caller after a callee threw and caught it, and through a static that holds it, so a
// load merged across the throw or the call would show. .NET: null before, not null after. Only whether it is null is printed (.NET
// does not promise the trace's text).
using System;

static class Program
{
    static Exception? s_held;

    static string Same()
    {
        var e = new InvalidOperationException("same");
        bool before = e.StackTrace == null;
        try { throw e; }
        catch (InvalidOperationException) { }
        bool after = e.StackTrace == null;
        return "same: " + before + " " + after;
    }

    static int ThrowAndCatch(Exception e)
    {
        try { throw e; }
        catch (Exception) { return 1; }
    }

    static string Caller()
    {
        var e = new FormatException("caller");
        bool before = e.StackTrace == null;
        int r = ThrowAndCatch(e);
        bool after = e.StackTrace == null;
        return "caller: " + before + " " + after + " " + r;
    }

    static int ThrowHeld()
    {
        try { throw s_held!; }
        catch (Exception) { return 2; }
    }

    static string Static()
    {
        s_held = new ArgumentException("static");
        bool before = s_held.StackTrace == null;
        int r = ThrowHeld();
        bool after = s_held.StackTrace == null;
        return "static: " + before + " " + after + " " + r;
    }

    static void Main()
    {
        Console.WriteLine(Same());
        Console.WriteLine(Caller());
        Console.WriteLine(Static());
    }
}
