public static class ExceptionPrograms
{
    public static int FilterBeforeFinally()
    {
        int state = 1;
        try
        {
            try { throw new InvalidOperationException(); }
            finally { state = 7; }
        }
        catch (InvalidOperationException) when (state == 1)
        {
            return state + 35;
        }
    }

    public static int FilterFailureContinuesSearch()
    {
        try { throw new InvalidOperationException(); }
        catch (InvalidOperationException) when (ThrowFromFilter()) { return -1; }
        catch (InvalidOperationException) { return 42; }
    }

    private static bool ThrowFromFilter() => throw new ArgumentException();

    public static int NestedFinallyOnLeave()
    {
        int state = 1;
        try
        {
            try { goto Done; }
            finally { state = state * 10 + 2; }
        }
        finally { state = state * 10 + 3; }

    Done:
        return state;
    }
}
