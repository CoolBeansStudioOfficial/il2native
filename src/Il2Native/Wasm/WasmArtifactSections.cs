using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using Il2Native.IL;
using Il2Native.IL.Ir;

namespace Il2Native.Wasm;

/// <summary>The version and program-supplied custom sections of the WASM artifact (SPEC 11.1.1).</summary>
internal static class WasmArtifactSections
{
    // The ABI version changes when the existing import surface or section format ceases to be compatible.
    internal const int AbiVersion = 1;

    static string CompilerVersion()
    {
        var assembly = typeof(WasmArtifactSections).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "0";
        int plus = version.IndexOf('+');
        return plus < 0 ? version : version[..plus];
    }

    internal static void Write(WasmModule module, ImmutableArray<ArtifactSection> sections, List<Diagnostic> diagnostics)
    {
        module.CustomSections.Add(new CustomSection("il2native.version",
            Encoding.UTF8.GetBytes($"il2native {CompilerVersion()}\nabi {AbiVersion}\n")));
        foreach (var section in sections)
        {
            var name = section.Name;
            if (name.Length == 0 || name == "name" || name.StartsWith("il2native.", StringComparison.Ordinal))
                diagnostics.Add(new(DiagnosticSeverity.Warning, DiagnosticIds.ReservedSection,
                    $"the resource {section.OriginName} names a section the compiler writes itself; left out") { Assembly = section.Assembly });
            else
                module.CustomSections.Add(new CustomSection(name, section.Bytes.ToArray()));
        }
    }
}
