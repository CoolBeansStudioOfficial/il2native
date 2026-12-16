public static class Fixture
{
    static int Shared() => -65;
    static int First() => Shared() * -2;
    static int Second() => Shared() + 153;
    public static int Main() => First() - Second();

    // The importer must never visit an unreachable body.
    static void Unused() => throw new Exception();
}
