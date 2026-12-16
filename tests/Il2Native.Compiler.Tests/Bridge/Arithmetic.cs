namespace Samples;

public static class Arithmetic
{
    public static int Runs;

    public static class Constants
    {
        public static readonly long Seed = long.MinValue + 123;
        public static readonly short Bias = -321;
        public static int Counter = 41;
    }

    public static class Lazy
    {
        public static readonly int Value = Record();
        private static int Record() => ++Runs * 7;
        public static int NoFieldAccess() => 13;
    }

    public static class Strict
    {
        public static readonly long Value;
        static Strict()
        {
            Runs++;
            Value = 100;
            Value += Other.Value;
        }

        public static int Touch() => Runs;
    }

    private static class Other
    {
        public static readonly long Value;
        static Other()
        {
            Runs++;
            Value = Strict.Value + 3;
        }
    }

    public static class Nested
    {
        public static long Total;
        public static void Recur(int depth)
        {
            if (depth != 0) Bounce(depth - 1);
        }

        static void Bounce(int depth)
        {
            Total += depth + 37;
            Recur(depth);
        }

        public static int Update(int delta)
        {
            Total = Total * 65537 + delta;
            return delta + 1;
        }

        public static int Evaluate(int x, long y) => (int)Fixture.Accumulate(x, y);
        public static int Evaluate(int x, int y) => Fixture.Bits(x, y);
    }
}
