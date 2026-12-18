public static class GenericPrograms
{
    public static int EchoTwoWidths() => Echo(7) + (int)Echo(35L);

    public static int Combined() => EchoTwoWidths() + Tag<int>() + Tag<long>() + NeedsDefault<int>();

    public static int ConstrainedCall() => NeedsStruct<int>();

    private static T Echo<T>(T value) => value;
    private static int Tag<T>() => 1;
    private static int NeedsStruct<T>() where T : struct => 3;
    private static int NeedsDefault<T>() where T : new() => 4;
    private sealed class Unrelated<T> { }
}
