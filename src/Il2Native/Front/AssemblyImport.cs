using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Types;

// Assembly/type loading, not the specification's frozen middle-end Program.
// The typed-SSA import still has legacy callers that consume reach facts.
internal sealed record LoadedAssemblies(IlContext Context, EcmaModule Main, MethodDesc? Entry,
    ImmutableArray<EcmaModule> RootModules);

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
        return new(context, main, entry, [.. application.Select(path => context.Load(Path.GetFileNameWithoutExtension(path)))]);
    }
}
