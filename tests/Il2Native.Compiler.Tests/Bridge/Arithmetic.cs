namespace Samples;

public static class Arithmetic
{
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
