#nullable enable
using System;

namespace Il2Native.IL
{
    public enum DiagnosticSeverity { Info, Warning, Error }

    /// <summary>A compiler diagnostic (SPEC 4.1), reported as MSBuild and Roslyn report theirs: severity, a stable id, the
    /// message, and the source position (from the PDB) or the assembly and member.</summary>
    public sealed record Diagnostic(DiagnosticSeverity Severity, string Id, string Message)
    {
        public string? File { get; init; }
        public int Line { get; init; }
        public int Column { get; init; }
        public string? Assembly { get; init; }
        public string? Member { get; init; }

        /// <summary>MSBuild's canonical form: "origin: severity id: message".</summary>
        public override string ToString()
        {
            var origin = File != null ? $"{File}({Line},{Math.Max(Column, 1)})" : Assembly ?? "il2native";
            var sev = Severity switch { DiagnosticSeverity.Error => "error", DiagnosticSeverity.Warning => "warning", _ => "info" };
            return $"{origin}: {sev} {Id}: {Message}" + (Member != null && File == null ? $" [{Member}]" : "");
        }
    }

    /// <summary>The ids il2native reports (stable: a project may suppress one by id).</summary>
    public static class DiagnosticIds
    {
        // build set-up
        public const string KeepMetadataUnknown = "IL2N0001";
        public const string ReservedSection = "IL2N0002";
        // native libraries and P/Invoke (SPEC 9)
        public const string LibraryWithoutWasm = "IL2N1001";
        public const string LibraryUnresolvedImports = "IL2N1002";
        public const string EntryPointMissing = "IL2N1003";
        public const string EntryPointSignature = "IL2N1004";
        public const string MarshallingUnsupported = "IL2N1005";
        public const string WebBindingUnsupported = "IL2N1006";
        // reflection and metadata (SPEC 4.3)
        public const string ReflectionUnfollowed = "IL2N2001";
        public const string AttributeNotKept = "IL2N2002";
        // code the module cannot run (SPEC 10)
        public const string NeedsCapability = "IL2N3001";
        public const string NoBody = "IL2N3002";
        public const string NotCompiled = "IL2N3003";
        public const string MissingIntrinsic = "IL2N3004";
        public const string RoundsBound = "IL2N3005";
        public const string ThrowingBody = "IL2N3006";
        // threads (SPEC 6)
        public const string MainThreadBlockingWait = "IL2N4001";
        // plugins (SPEC 12.1): a plugin's own ids are kept as it gives them
    }
}
