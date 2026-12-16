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

    static int Rotate(int a, int b, int n)
    {
        if (n < 0) return -1;
        while (n > 0)
        {
            (a, b) = (b, a);
            n--;
        }
        return Difference(a, b);
    }

    static int Choose(int a, int b) => Difference(a, (uint)a < (uint)b ? First() : Second());

    static int Dispatch(int key, int seed) => Difference(seed, key switch
    {
        0 or 4 => seed + 5,
        1 => First(),
        2 => Second(),
        3 => seed * 7,
        6 => Shared(),
        _ => -19
    });

    static int CheckDispatch()
    {
        int hash = 0;
        for (int key = -1; key <= 7; key++)
            hash = hash * 31 + Dispatch(key, key + 17);
        return hash;
    }

    public static int Main() => CheckDispatch() + Rotate(27, 4, 3) + Rotate(27, 4, 0) * 2 + Rotate(1, 2, -3)
        + Choose(-1, 1) + Choose(2, 4) + Mix(First(), Shared(), 64, int.MinValue, Second())
        + Difference(int.MaxValue, -1) + Reassign(Shared());

    // The importer must never visit an unreachable body.
    static void Unused() => throw new Exception();
}
