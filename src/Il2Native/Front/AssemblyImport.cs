using System.Collections.Immutable;
using Il2Native.IL.Ir;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Types;

// Assembly/type loading, not the specification's frozen middle-end Program.
// The typed-SSA import still has legacy callers that consume reach facts.
internal sealed record LoadedAssemblies(IlContext Context, EcmaModule Main, MethodDesc? Entry,
    ImmutableArray<EcmaModule> RootModules, ImmutableArray<ArtifactSection> ArtifactSections, DefinitionSources Sources);

internal static class AssemblyImport
{
    internal static bool IsManagedAssembly(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            return pe.HasMetadata && pe.GetMetadataReader().IsAssembly;
        }
        catch (BadImageFormatException) { return false; }
    }

    internal static LoadedAssemblies Load(TargetDetails target, string mainPath, IReadOnlyList<string> application,
        IReadOnlyList<string> framework)
    {
        var context = new IlContext(target);
        context.AddAssemblies(application.Concat(framework).Append(mainPath));
        context.SetCoreLib();
        var main = context.Load(Path.GetFileNameWithoutExtension(mainPath));
        var entry = main.EntryPoint;
        ImmutableArray<EcmaModule> roots = [.. application.Select(path => context.Load(Path.GetFileNameWithoutExtension(path)))];
        return new(context, main, entry, roots, ReadArtifactSections(main, roots), new DefinitionSources(context));
    }

    // Program and package payloads in assembly-name and metadata order, not framework resources.
    static ImmutableArray<ArtifactSection> ReadArtifactSections(EcmaModule main, ImmutableArray<EcmaModule> roots)
    {
        var sections = ImmutableArray.CreateBuilder<ArtifactSection>();
        foreach (var module in roots.Prepend(main).Distinct().OrderBy(m => m.Assembly.GetName().Name, StringComparer.Ordinal))
        {
            var metadata = module.MetadataReader;
            foreach (var handle in metadata.ManifestResources)
            {
                var resource = metadata.GetManifestResource(handle);
                var origin = metadata.GetString(resource.Name);
                if (!resource.Implementation.IsNil || !origin.StartsWith(ArtifactSection.ResourcePrefix, StringComparison.Ordinal)) continue;
                var directory = module.PEReader.PEHeaders.CorHeader!.ResourcesDirectory;
                var block = module.PEReader.GetSectionData(directory.RelativeVirtualAddress);
                var reader = block.GetReader((int)resource.Offset, block.Length - (int)resource.Offset);
                int length = reader.ReadInt32();
                sections.Add(new(origin[ArtifactSection.ResourcePrefix.Length..], ImmutableArray.CreateRange(reader.ReadBytes(length)),
                    module.Assembly.GetName().Name!, origin));
            }
        }
        return sections.ToImmutable();
    }
}
