using System.Collections.Immutable;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Types;

/// <summary>Lexical member names and the inherited default-member name. These
/// facts do not say which name queries or runtime members are reachable.</summary>
internal readonly record struct TypeMemberSource(ImmutableArray<string> Names, string? DefaultMember)
{
    internal static TypeMemberSource Read(MetadataType type)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        string? defaultMember = null;
        for (MetadataType? current = type; current != null; current = current.BaseType as MetadataType)
        {
            foreach (var field in current.GetFields()) names.Add(field.GetName());
            foreach (var method in current.GetMethods()) names.Add(method.GetName());
            foreach (var nested in current.GetNestedTypes()) names.Add(nested.GetName());
            if (current.GetTypeDefinition() is not EcmaType ecma) continue;
            var reader = ecma.MetadataReader;
            var definition = reader.GetTypeDefinition(ecma.Handle);
            foreach (var handle in definition.GetProperties())
                names.Add(reader.GetString(reader.GetPropertyDefinition(handle).Name));
            foreach (var handle in definition.GetEvents())
                names.Add(reader.GetString(reader.GetEventDefinition(handle).Name));
            if (defaultMember == null &&
                ecma.GetDecodedCustomAttribute("System.Reflection", "DefaultMemberAttribute") is { } value &&
                value.FixedArguments.Length == 1 && value.FixedArguments[0].Value is string name)
                defaultMember = name;
        }
        return new([.. names.Order(StringComparer.Ordinal)], defaultMember);
    }
}
