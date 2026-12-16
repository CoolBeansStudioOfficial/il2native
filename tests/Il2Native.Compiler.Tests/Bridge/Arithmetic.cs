namespace Samples;

public static class Arithmetic
{
    public static class Nested
    {
        public static int Evaluate(int x, long y) => (int)Fixture.Accumulate(x, y);
        public static int Evaluate(int x, int y) => Fixture.Bits(x, y);
    }
}
