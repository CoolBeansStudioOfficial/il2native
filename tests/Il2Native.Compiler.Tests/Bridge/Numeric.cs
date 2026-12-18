namespace Samples;

public static class Left
{
    public static class Middle
    {
        public static class Numeric
        {
            public static int Compute(int value, int count) => Fixture.Bits(value, count);
        }
    }
}

public static class Right
{
    public static class Middle
    {
        public static class Numeric
        {
            public static int Compute(int value, int count) => Fixture.Bits(value, count) + 77;
        }
    }
}

public static class Numeric
{
    public static int Compute(int value, int count) => Fixture.Bits(value, count);
    public static long Compute(long value, int count) => Fixture.Accumulate(count, value);

    public static T Echo<T>(T value) => value;
    public static int NeedsStruct<T>() where T : struct => 3;
}
