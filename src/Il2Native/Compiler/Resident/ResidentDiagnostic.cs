namespace Il2Native.Compiler.Resident;

/// <summary>A resident compilation error as published by the selected executor.</summary>
public sealed record ResidentDiagnostic(string Id, string Severity, string Message)
{
    public ResidentDiagnosticOrigin? Origin { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ResidentDependencyMiss? DependencyMiss { get; init; }
}

/// <summary>A method definition in the input assembly array (root at index zero).</summary>
public sealed record ResidentDiagnosticOrigin(uint AssemblyIndex, uint MethodToken,
    string? AssemblyName = null, string? MethodName = null);

/// <summary>The exact direct-call declaration requested by a failed Program freeze.</summary>
public sealed record ResidentDependencyMiss(uint IlOffset, uint AssemblyIndex, uint MethodToken,
    uint BoundShape, uint SelectedOrdinalPlusOne)
{
    public string Rule => "DirectCallDeclaration";
}

/// <summary>The resident compiler rejected a compilation without publishing an artifact.</summary>
public sealed class ResidentCompilationException : NotSupportedException
{
    public ResidentDiagnostic Diagnostic { get; }

    internal ResidentCompilationException(ResidentDiagnostic diagnostic)
        : base(Format(diagnostic)) => Diagnostic = diagnostic;

    private static string Format(ResidentDiagnostic diagnostic)
    {
        string message = $"{diagnostic.Severity} {diagnostic.Id}: {diagnostic.Message}";
        if (diagnostic.Origin is not { } origin) return message;
        string assembly = origin.AssemblyName ?? $"assembly[{origin.AssemblyIndex}]";
        string method = origin.MethodName is { } name ? $"{name} (0x{origin.MethodToken:X8})" : $"method 0x{origin.MethodToken:X8}";
        string location = $"{assembly}!{method}";
        if (diagnostic.DependencyMiss is { } miss)
            return $"{location} IL_{miss.IlOffset:X4}: {message} Rule {miss.Rule}; expected assembly[{miss.AssemblyIndex}] method 0x{miss.MethodToken:X8} (shape 0x{miss.BoundShape:X8}, selected one-based ordinal {miss.SelectedOrdinalPlusOne}).";
        return $"{location}: {message}";
    }
}

// One presentation catalog serves both hosts. The executor selects the status;
// formatting it after publication does not read or interpret intermediate state.
internal static class ResidentDiagnostics
{
    internal static IReadOnlyDictionary<uint, ResidentDiagnostic> Catalog { get; } =
        new Dictionary<uint, ResidentDiagnostic>
        {
            [1] = Error("ILN1001", "Invalid PE header."),
            [2] = Error("ILN1002", "Invalid CLI header."),
            [3] = Error("ILN1003", "Invalid metadata root."),
            [4] = Error("ILN1004", "Invalid metadata stream directory."),
            [5] = Error("ILN1005", "Invalid metadata tables."),
            [6] = Error("ILN1006", "Invalid managed entry point metadata."),
            [7] = Error("ILN1007", "Invalid method body or exception section."),
            [IntegerSignatures.Malformed] = Error("ILN1008", "Invalid method or local signature."),
            [IntegerSignatures.Unsupported] = Error("ILN1009", "Signature is outside the supported resident subset."),
            [10] = Error("ILN1010", "Invalid entry point dependency metadata."),
            [11] = Error("ILN1011", "A reachable initializer requires effects not supported by the resident compiler."),
            [IntegerGraph.Invalid] = Error("ILN1012", "Invalid reachable IL or inconsistent control flow."),
            [SsaRows.Unsupported] = Error("ILN1013", "Reachable IL requires semantics outside the supported resident subset."),
            [SsaRows.CapacityExceeded] = Error("ILN1014", "The resident IL graph exceeded its capacity."),
            [ResidentFreeze.NoEntry] = Error("ILN1015", "No eligible entry point or export was found."),
            [ResidentFreeze.UndeclaredCall] = Error("ILN1016", "A reachable direct call has no matching declaration at Program freeze."),
            [ResidentWasm.OutputFull] = Error("ILN1017", "The WASM module exceeded the emission buffer."),
            [FrameOwnership.Escape] = Error("ILN1018", "An array lifetime could not be proved within the supported ownership model."),
            [FrameOwnership.InvalidPlan] = Error("ILN1019", "The array lifetime plan did not pass verification."),
            [ResidentWasm.InvalidRegion] = Error("ILN1020", "The managed stack region has an invalid base or size for the target's initial memory."),
            [ExportRoots.Invalid] = Error("ILN1021", "Invalid or unsupported WASM export declaration."),
            [MemberBinding.Unresolved] = Error("ILN1022", "A referenced member could not be bound uniquely."),
            [RegisterPlan.InvalidOperation] = Error("ILN1023", "A reachable operation did not pass lowering verification."),
            [ResidentFreeze.InvalidDirectory] = Error("ILN1024", "The scanned method directory failed Program freeze verification."),
            [ResidentFreeze.DuplicateIdentity] = Error("ILN1025", "Two reached methods have the same canonical identity."),
            [ResidentJobs.Unrooted] = Error("ILN1026", "A planned job has no verified demand from a root."),
            [ResidentWasm.InvalidFragments] = Error("ILN1027", "The encoded WASM section ranges do not form a linkable module."),
            [MemberBinding.InvalidCallSite] = Error("ILN1028", "A template worker reported a call outside its checked live body."),
            [uint.MaxValue] = Error("ILN1099", "The resident compiler could not validate its entry closure.")
        };

    internal static ResidentDiagnostic Unknown { get; } = Error("ILN1000", "The executor published an unknown failure code.");

    private static ResidentDiagnostic Error(string id, string message) => new(id, "error", message);
}
