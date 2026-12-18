public static class GenericPrograms
{
    public static int EchoTwoWidths() => Echo(7) + (int)Echo(35L);

    public static int Combined() => EchoTwoWidths() + Tag<int>() + Tag<long>() + NeedsDefault<int>();

    public static int ConstrainedCall() => NeedsStruct<int>();

    public static int SymbolicFlow() => EchoAlongFlow(11) + (int)EchoAlongFlow(31L);
    public static int ForwardedFlow() => Forward(17) + (int)Forward(25L);

    public static int ForwardedLater() => (int)Forward(25L) + ViaInt32();

    private static int ViaInt32() => Forward(17);

    private static T Forward<T>(T value)
    {
        if (Noise(12) == 0) return Echo(value);
        return Forward(value);
    }

    private static T EchoAlongFlow<T>(T value)
    {
        if (Noise(12) != 0) return value;
        _ = Noise(0);
        return value;
    }

    private static int Noise(int value) => value - 12;

    private static T Echo<T>(T value) => value;
    private static int Tag<T>() => 1;
    private static int NeedsStruct<T>() where T : struct => 3;
    private static int NeedsDefault<T>() where T : new() => 4;
    private sealed class Unrelated<T> { }
}
