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

    public static int SimpleFinallyOnLeave()
    {
        int state = 1;
        try
        {
            state = 2;
            goto Done;
        }
        finally { state = state * 10 + 5; }

    Done:
        return state;
    }

    public static int FinallyViaCall() => SimpleFinallyOnLeave() + 1;

    public static int FinallyWithPureCall()
    {
        int state = 1;
        try { state = PureChain(state); }
        finally { state = state * 10 + 5; }
        return state;
    }

    public static int FinallyWithUnrelatedArray()
    {
        var array = new int[1];
        array[0] = 7;
        return array[0] + FinallyWithPureCall();
    }

    public static int FinallyWithOutsideArrays()
    {
        var retained = new int[1];
        retained[0] = 4;
        int state = 1;
        try { state = PureChain(state); }
        finally { state = state * 10 + 5; }
        var after = new int[1];
        after[0] = state;
        return retained[0] + after[0];
    }

    public static int FinallyCallsCalleeWithOutsideArrays()
    {
        int state = 1;
        try { state = FinallyWithOutsideArrays(); }
        finally { state++; }
        return state;
    }

    private static int DivideSmall(int value) => -19 / value;

    public static int ArrayThenDivide()
    {
        var values = new int[1];
        return DivideSmall(values[0]);
    }

    public static int FinallyCallsDivision()
    {
        int state = 4;
        try { state = DivideSmall(state); }
        finally { state++; }
        return state;
    }

    private static int DivideFloatBy(int denominator)
    {
        double quotient = 1.0 / denominator;
        return quotient == double.PositiveInfinity ? 40 : 0;
    }

    public static int FinallyCallsFloatDivision()
    {
        int state = 0;
        try { state = DivideFloatBy(state); }
        finally { state += 2; }
        return state;
    }

    public static int FinallyWithProtectedArray()
    {
        int state = 1;
        try
        {
            var values = new int[1];
            values[0] = state + 2;
            state = values[0];
        }
        finally { state = state * 10 + 5; }
        return state;
    }

    public static int FinallyWithPostCleanupCall()
    {
        int state = 1;
        try { state = 3; }
        finally { state = state * 10 + 5; }
        return state + ArrayChain(1);
    }

    public static int FinallyWithMixedCalls()
    {
        int state = 1;
        try { state = PureChain(state); }
        finally { state = state * 10 + 5; }
        return state + ArrayChain(1);
    }

    public static int FinallyWithEffectfulCall()
    {
        int state = 1;
        try { state = ArrayChain(state); }
        finally { state = state * 10 + 5; }
        return state;
    }

    private static int PureChain(int value) => PureLeaf(value);
    private static int PureLeaf(int value) => value <= 1 ? value + 2 : PureChain(value - 1) + 1;

    private static int ArrayChain(int value) => ArrayCycle(value);
    private static int ArrayCycle(int value) => value <= 1 ? ArrayLeaf(value) : ArrayChain(value - 1);
    private static int ArrayLeaf(int value)
    {
        var array = new int[value];
        array[0] = 4;
        return array[0];
    }

    public static int SeparateFinallyHandlers()
    {
        int state = 1;
        try { state++; }
        finally { state *= 10; }
        state += 2;
        try { state += 3; }
        finally { state *= 10; }
        return state;
    }

    public static int SeparateFinallyWithProtectedCall()
    {
        int state = 1;
        try { state++; }
        finally { state *= 10; }
        state += 2;
        try { state += ArrayChain(1); }
        finally { state *= 10; }
        return state;
    }

    public static int NestedFinallyWithTwoDestinations() => NestedSplit(0) + NestedSplit(1);

    public static int NestedFinallyWithTwoDynamicHandlers() =>
        NestedTwoDynamic(0) + NestedTwoDynamic(1) + NestedTwoDynamic(2);

    private static int NestedTwoDynamic(int choice)
    {
        int state = 1;
        try
        {
            try
            {
                if (choice == 0) goto InnerDone;
                if (choice == 1) goto Left;
                goto Right;
            }
            finally { state = state * 10 + 2; }
        InnerDone:
            state = state * 10 + 4;
        }
        finally { state = state * 10 + 3; }
    Left:
        return state;
    Right:
        return state + 1000;
    }

    public static int ThreeNestedFinally()
    {
        int state = 1;
        try
        {
            try
            {
                try { goto Done; }
                finally { state = state * 10 + 2; }
            }
            finally { state = state * 10 + 3; }
        }
        finally { state = state * 10 + 4; }
    Done:
        return state;
    }

    private static int NestedSplit(int choice)
    {
        int state = 1;
        try
        {
            try
            {
                if (choice == 0) goto InnerDone;
                goto Done;
            }
            finally { state = state * 10 + 2; }
        InnerDone:
            state = state * 10 + 4;
        }
        finally { state = state * 10 + 3; }
    Done:
        return state;
    }

    public static int NestedThenOuterLeave()
    {
        int state = 1;
        try
        {
            try { goto InnerDone; }
            finally { state = state * 10 + 2; }
        InnerDone:
            state = state * 10 + 4;
        }
        finally { state = state * 10 + 3; }
        return state;
    }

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
