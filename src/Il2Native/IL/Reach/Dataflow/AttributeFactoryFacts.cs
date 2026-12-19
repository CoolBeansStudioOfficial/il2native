#nullable enable
using System.Collections.Immutable;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Reach.Dataflow;

// Typed factory inputs shared by Scan, the frozen program and the emitter.
// These facts have no code-emission state or scanner dependency.
internal enum AttributeValueKind : byte { I32, I64, F32, F64, String, Type, Box, Array }
internal sealed record AttributeValueRecipe(
    AttributeValueKind Kind, object? Value = null, TypeDesc? Type = null,
    ImmutableArray<AttributeValueRecipe> Elements = default);
internal sealed record AttributeAssignmentRecipe(
    string? Name, FieldDesc? Field, MethodDesc? Setter, AttributeValueRecipe Value);
internal sealed record AttributeFactoryRecipe(
    AttributeSource Source, ImmutableArray<AttributeValueRecipe> Parameters,
    ImmutableArray<AttributeAssignmentRecipe> Assignments);
internal readonly record struct AssemblyAttributePresence(AssemblyAttributeMetadataKey Key, TypeDesc Type);
internal readonly record struct AssemblyAttributeFactoryRow(
    AssemblyAttributeMetadataKey Key, MethodDesc Constructor, AttributeFactoryRecipe? Recipe, string? DecodeError);
