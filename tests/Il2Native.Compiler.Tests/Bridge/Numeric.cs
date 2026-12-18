namespace Samples;

public static class Numeric
{
    public static int Compute(int value, int count) => Fixture.Bits(value, count);
    public static long Compute(long value, int count) => Fixture.Accumulate(count, value);
}
