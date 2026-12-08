// The two passes of exception handling: a filter runs before the finally blocks between the throw and its catch; an exception
// thrown and caught inside a finally block that runs during the unwind does not disturb the exception being unwound.
using System;

sealed class OriginalException : Exception;
sealed class ReplacementException : Exception;

static class Program
{
    static readonly System.Collections.Generic.List<int> Events = [];
    static void Mark(int x) => Events.Add(x);
    static bool LogFilter(int v, bool accept) { Mark(v); return accept; }
    static void Show(string name) { Console.WriteLine(name + ": " + string.Join(",", Events)); Events.Clear(); }

    static void Main()
    {
        var original = new OriginalException();
        var replacement = new ReplacementException();

        try
        {
            try { Mark(1); throw original; }
            finally
            {
                Mark(3);
                try { throw replacement; }
                catch (ReplacementException) { Mark(4); }
            }
        }
        catch (OriginalException observed) when (LogFilter(2, true)) { Mark(5); Console.WriteLine(ReferenceEquals(observed, original)); }
        Show("nested catch in finally");

        try
        {
            try { Mark(1); throw original; }
            finally { Mark(3); }
        }
        catch (OriginalException) when (LogFilter(2, true)) { Mark(4); }
        Show("filter before finally");

        try
        {
            try
            {
                try { Mark(1); throw original; }
                finally { Mark(4); }
            }
            catch (OriginalException) when (LogFilter(2, false)) { Mark(99); }
        }
        catch (OriginalException) when (LogFilter(3, true)) { Mark(5); }
        Show("two filters");
    }
}
