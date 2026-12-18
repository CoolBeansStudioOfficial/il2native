public static class GenericPrograms
{
    public static int EchoTwoWidths() => Echo(7) + (int)Echo(35L);

    private static T Echo<T>(T value) => value;
}
