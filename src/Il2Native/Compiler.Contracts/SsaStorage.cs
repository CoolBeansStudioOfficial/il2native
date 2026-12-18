namespace Il2Native.Compiler.Resident;

/// <summary>Managed storage types in typed SSA; not the back-end storage actions.</summary>
internal static class SsaStorage
{
    internal const uint UnsupportedSignature = 9;
    internal const uint Void = 1, Boolean = 2, Char = 3, I1 = 4, U1 = 5, I2 = 6, U2 = 7,
        I4 = 8, U4 = 9, I8 = 10, U8 = 11, R4 = 12, R8 = 13, NativeInt = 0x18, NativeUInt = 0x19, IntArray = 0x1d;

    internal const uint GenericParameter0 = 0xfe, GenericStackType = 5; // symbolic until instance projection
}
