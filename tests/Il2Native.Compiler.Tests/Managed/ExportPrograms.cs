using System.Runtime.InteropServices;

// Cross an eight-worker import boundary. Both batches discover the same
// non-exported callee, which must have one stable directory entry.
public static class ExportPrograms
{
    static int Twice(int x) => x + x;

    [UnmanagedCallersOnly(EntryPoint = "twice")]
    static int First(int x) => Twice(x);

    [UnmanagedCallersOnly(EntryPoint = "second")]
    static int Second() => 2;

    [UnmanagedCallersOnly(EntryPoint = "third")]
    static int Third() => 3;

    [UnmanagedCallersOnly(EntryPoint = "fourth")]
    static int Fourth() => 4;

    [UnmanagedCallersOnly(EntryPoint = "fifth")]
    static int Fifth() => 5;

    [UnmanagedCallersOnly(EntryPoint = "sixth")]
    static int Sixth() => 6;

    [UnmanagedCallersOnly(EntryPoint = "seventh")]
    static int Seventh() => 7;

    [UnmanagedCallersOnly(EntryPoint = "nothing")]
    static void Nothing() { }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)], EntryPoint = "δοκιμή")]
    static int Last(int x) => Twice(x) + 1;
}
