using Il2Native.Compiler.Resident;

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
    public static WasmTarget Default { get; } = new();

    // Bind exactly once, before any import. The compiler runner receives
    // only the neutral emitter interface and never interprets this policy.
    internal IResidentEmitter Bind()
    {
        Validate();
        return new Emitter(new WasmLayout(Width == AddressWidth.Bits64, InitialPages, MaximumPages,
            StackBase, StackBytes, Memory64 == FeaturePolicy.Required,
            BulkMemory == FeaturePolicy.Required, Exceptions == FeaturePolicy.Required));
    }

    private sealed class Emitter(WasmLayout layout) : IResidentEmitter
    {
        public bool WidePointers => layout.Wide;
        private static readonly ArtifactDiagnostic[] Errors =
        [
            new(ResidentWasm.OutputFull, "ILN1017", "The WASM module exceeded the emission buffer."),
            new(ResidentWasm.InvalidRegion, "ILN1020", "The managed stack region has an invalid base or size for the target's initial memory."),
            new(ResidentWasm.InvalidFragments, "ILN1027", "The encoded WASM section ranges do not form a linkable module."),
        ];

        public int FragmentWords => ResidentWasm.FragmentWords;
        public ReadOnlySpan<ArtifactDiagnostic> Diagnostics => Errors;
        public void Encode<T, TOps>(TOps destination, LowModule<T, TOps> program, Span<T> fragments)
            where TOps : IByteWords<T> => ResidentWasm.Encode(destination, program, layout, fragments);
        public void Link<T, TOps>(TOps destination, ReadOnlySpan<T> fragments, Span<T> publication)
            where TOps : IByteWords<T> => ResidentWasm.Link(destination, fragments, layout, publication);
    }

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
