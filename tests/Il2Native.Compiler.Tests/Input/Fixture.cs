public static class Fixture
{
    static int Shared() => -65;
    static int First() => Shared() * -2;
    static int Second() => Shared() + 153;
    static int Difference(int a, int b) => a - b;
    static int Mix(int a, int b, int c, int d, int e) => Difference(e, a) + b * c - d;
    static int Reassign(int value)
    {
        int initial = First();
        int saved = Difference(initial, value);
        int changed = Difference(value, value = Second());
        return Difference(saved, changed) + value * initial;
    }

    public static int Main() => Mix(First(), Shared(), 64, int.MinValue, Second())
        + Difference(int.MaxValue, -1) + Reassign(Shared());

    // The importer must never visit an unreachable body.
    static void Unused() => throw new Exception();
}
