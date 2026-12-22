#nullable enable
using System.Collections.Immutable;

namespace Il2Native.IL.Ir;

/// <summary>Artifact payload declared by the program. The name and bytes are input facts;
/// the selected writer decides how to represent them and which names it reserves.</summary>
public sealed record ArtifactSection(string Name, ImmutableArray<byte> Bytes, string Assembly, string OriginName)
{
    // This manifest-resource convention is for output payloads, not managed runtime resources.
    internal const string ResourcePrefix = "il2native.section:";
}
