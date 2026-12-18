using System.Runtime.InteropServices;

namespace Samples;

public static class NativeTransport
{
    [UnmanagedCallersOnly(EntryPoint = "native_i")]
    private static nint ExportNative(nint value) => Identity(value);

    [UnmanagedCallersOnly(EntryPoint = "native_u")]
    private static nuint ExportNativeUnsigned(nuint value) => value;

    private static nint Identity(nint value) => value;
}
