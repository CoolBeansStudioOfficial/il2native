namespace Il2Native.Compiler;

public enum AddressWidth { Bits32 = 32, Bits64 = 64 }
public enum FeaturePolicy { Permitted, Required, Forbidden }

/// <summary>Core WASM layout and host contract. Memory sizes are in 64 KiB pages.</summary>
public sealed record WasmTarget(
    AddressWidth Width = AddressWidth.Bits32,
    long InitialPages = 1,
    long? MaximumPages = null,
    long? HostPageLimit = null,
    FeaturePolicy Exceptions = FeaturePolicy.Permitted,
    FeaturePolicy Memory64 = FeaturePolicy.Permitted,
    long StackBase = 32768,
    int StackBytes = 32768,
    FeaturePolicy BulkMemory = FeaturePolicy.Permitted)
{
    internal void Validate()
    {
        if (!Enum.IsDefined(Width) || !Enum.IsDefined(Exceptions) || !Enum.IsDefined(Memory64) || !Enum.IsDefined(BulkMemory))
            throw new ArgumentException("Unknown WASM layout or feature policy");
        if (Width == AddressWidth.Bits64 && Memory64 == FeaturePolicy.Forbidden)
            throw new NotSupportedException("wasm64 requires memory64 for linear memory");
        long limit = Width == AddressWidth.Bits64 ? 1L << 48 : 1L << 16;
        if (HostPageLimit is long host)
        {
            if (host < 0) throw new ArgumentOutOfRangeException(nameof(HostPageLimit));
            limit = Math.Min(limit, host);
        }
        if (InitialPages < 0 || InitialPages > limit)
            throw new ArgumentOutOfRangeException(nameof(InitialPages));
        if (MaximumPages is long max && (max < InitialPages || max > limit))
            throw new ArgumentOutOfRangeException(nameof(MaximumPages));
    }
}
