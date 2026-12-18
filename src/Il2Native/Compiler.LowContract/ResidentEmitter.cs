namespace Il2Native.Compiler.Resident;

// The runner knows only how much fragment space to reserve and the target's
// pointer width. Policy resolution, instruction selection, and the meaning
// of every artifact byte belong to the chosen emitter.
internal interface IResidentEmitter
{
    bool WidePointers { get; }
    int FragmentWords { get; }
    ReadOnlySpan<ArtifactDiagnostic> Diagnostics { get; }
    void Encode<T, TOps>(TOps destination, LowModule<T, TOps> program, Span<T> fragments)
        where TOps : IByteWords<T>;
    void Link<T, TOps>(TOps destination, ReadOnlySpan<T> fragments, Span<T> publication)
        where TOps : IByteWords<T>;
}

internal readonly record struct ArtifactDiagnostic(uint Status, string Id, string Message);
