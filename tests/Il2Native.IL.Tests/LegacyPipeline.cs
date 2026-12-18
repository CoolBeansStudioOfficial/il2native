using Il2Native.IL.Lower;
using Internal.TypeSystem;

namespace Il2Native.IL.Tests;

internal static class LegacyPipeline
{
    // Focused tests set up the middle end themselves; use the production driver
    // for the handoff, rather than keeping a second encoding path in lowering.
    internal static byte[] Compile(this IlCompiler compiler, MethodDesc entry) =>
        Il2NativeCompiler.Encode(compiler.Lower(entry), compiler.BackEnd).Bytes;
}
