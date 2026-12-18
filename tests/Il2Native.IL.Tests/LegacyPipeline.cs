using Il2Native.IL.Lower;
using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

internal static class LegacyPipeline
{
    // Focused tests set up the middle end themselves; use the production driver
    // for the handoff, rather than keeping a second encoding path in lowering.
    internal static byte[] Compile(this IlCompiler compiler, MethodDesc entry) =>
        Il2NativeCompiler.Encode(compiler.Lower(entry), TestConfiguration.NewBackEnd()).Bytes;

    internal static void LoadNatives(this IlCompiler compiler, string path) =>
        compiler.UseNativeInputs(Il2NativeCompiler.PrepareNativeInputs(TestConfiguration.NewBackEnd(), path, []));

    internal static void CopyNativeLibraries(this IlCompiler compiler, string dir)
    {
        foreach (var file in compiler.FilesBesideModule())
        {
            var destination = Path.Combine(dir, Path.GetFileName(file));
            if (!string.Equals(Path.GetFullPath(file), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                File.Copy(file, destination, true);
        }
    }
}
