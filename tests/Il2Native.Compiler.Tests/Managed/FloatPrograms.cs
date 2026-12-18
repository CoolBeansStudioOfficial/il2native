public static class FloatPrograms
{
    private static double Widen(float value, int increment) => (double)value + increment;
    private static float Narrow(double value) => (float)value;
    private static float Identity(float value) => value;

    public static int RoundTrip() =>
        Narrow(Widen(16777216f, 1)) == 16777216f && Widen(16777216f, 1) == 16777217.0 ? 17 : 0;

    private static float StepSingle(int remaining, float value) =>
        remaining == 0 ? value : StepSingle(remaining - 1, value + 1f);
    private static double StepDouble(int remaining, double value) =>
        remaining == 0 ? value : StepDouble(remaining - 1, value + 1.0);

    public static int Recursive() =>
        StepSingle(3, 16777216f) == 16777216f && StepDouble(3, 16777216.0) == 16777219.0 ? 40 : 0;

    private static int Classify(float value) => value != 0 && !(value < 0) && !(value > 0) ? 1 : 0;

    public static int NonFinite() =>
        1.0 / Identity(-0.0f) == double.NegativeInfinity && Classify(Identity(float.NaN)) == 1 ? 65 : 0;

    private static double UpdateArgument(float value, double delta)
    {
        value += (float)delta;
        delta += value;
        return delta;
    }

    public static int ArgumentUpdates() => UpdateArgument(0.5f, 2.25) == 5.0 ? 97 : 0;
}
