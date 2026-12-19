using System.Collections.Immutable;
using Internal.TypeSystem;

namespace Il2Native.IL.Reach.Dataflow;

/// <summary>Frozen lexical inputs of literal reflection. A library's literals
/// apply only to the type definitions its own source names.</summary>
internal sealed record LiteralReflectionNames(
    ImmutableHashSet<string> Program, ImmutableArray<LiteralLibraryNames> Libraries)
{
    internal bool Has(MetadataType type, string name)
    {
        if (Program.Contains(name)) return true;
        if (type.HasInstantiation && !type.IsGenericDefinition) return false;
        foreach (var (refs, names) in Libraries)
            if (names.Contains(name) && refs.Contains(type.GetTypeDefinition())) return true;
        return false;
    }
}

internal readonly record struct LiteralLibraryNames(
    ImmutableHashSet<TypeDesc> Refs, ImmutableHashSet<string> Names);
