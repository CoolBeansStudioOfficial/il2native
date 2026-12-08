#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Internal.TypeSystem.Ecma;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

// The module's own custom sections (SPEC 11.1.1):
//   - il2native.version: "il2native <compiler version>\nabi <ABI version>\n", so a host can refuse a module it does not
//     understand (host/engine.mjs checkAbi). The ABI version changes when the import surface or a section's format
//     does in a way an older host cannot follow.
//   - the sections a project or a package supplies, written as given: a manifest resource of one of the program's
//     own assemblies (not the framework's) whose logical name is `il2native.section:<name>` becomes the custom section
//     <name> (a project: <EmbeddedResource Include="x.bin" LogicalName="il2native.section:my.section" />). Such a
//     resource is not one of the program's resources (Assemblies.cs leaves it out). Order: the assemblies by name,
//     then each one's resources in metadata order, so the module is the same on every machine.
public sealed partial class IlCompiler
{
    /// <summary>The ABI version the version section records.</summary>
    public const int AbiVersion = 1;

    internal const string SectionResourcePrefix = "il2native.section:";

    /// <summary>The compiler's version as the version section gives it (its informational version, without the
    /// source revision so that builds of the same release agree).</summary>
    public static string CompilerVersion
    {
        get
        {
            var v = typeof(IlCompiler).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(IlCompiler).Assembly.GetName().Version?.ToString() ?? "0";
            int plus = v.IndexOf('+');
            return plus < 0 ? v : v[..plus];
        }
    }

    void AddProgramSections()
    {
        Module.CustomSections.Add(new CustomSection("il2native.version", Encoding.UTF8.GetBytes($"il2native {CompilerVersion}\nabi {AbiVersion}\n")));
        var modules = new List<EcmaModule>();
        if (ProgramModule != null) modules.Add(ProgramModule);
        foreach (var m in ExportModules) if (!modules.Contains(m)) modules.Add(m);
        foreach (var m in modules.OrderBy(m => m.Assembly.GetName().Name, StringComparer.Ordinal))
        {
            var md = m.MetadataReader;
            foreach (var h in md.ManifestResources)
            {
                var r = md.GetManifestResource(h);
                var name = md.GetString(r.Name);
                if (!r.Implementation.IsNil || !name.StartsWith(SectionResourcePrefix, StringComparison.Ordinal)) continue;
                var section = name[SectionResourcePrefix.Length..];
                if (section.Length == 0 || section == "name" || section.StartsWith("il2native.", StringComparison.Ordinal))
                {
                    Diagnostics.Add(new Diagnostic(DiagnosticSeverity.Warning, DiagnosticIds.ReservedSection, $"the resource {name} names a section the compiler writes itself; left out") { Assembly = m.Assembly.GetName().Name });
                    continue;
                }
                var dir = m.PEReader.PEHeaders.CorHeader!.ResourcesDirectory;
                var block = m.PEReader.GetSectionData(dir.RelativeVirtualAddress);
                var reader = block.GetReader((int)r.Offset, block.Length - (int)r.Offset);
                int len = reader.ReadInt32();
                Module.CustomSections.Add(new CustomSection(section, reader.ReadBytes(len)));
            }
        }
    }
}
