using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Types;

/// <summary>Normalized, build-local lexical facts. Interpreting names or type references for trimming is separate.
/// Read the two inventories independently: listing user strings does not open any method body.</summary>
internal sealed class ModuleSourceFacts(EcmaModule module)
{
    readonly Lazy<ImmutableArray<string>> _strings = new(() => ReadStrings(module));
    readonly Lazy<ImmutableHashSet<TypeDesc>> _externalTypes = new(() => ReadExternalTypeTokens(module));
    readonly Lazy<ImmutableArray<AttributeDefinition>> _assemblyAttributes = new(() =>
        [.. module.MetadataReader.GetAssemblyDefinition().GetCustomAttributes()
            .Select(handle => new AttributeDefinition(module, handle))]);

    internal ImmutableArray<string> UserStrings => _strings.Value;
    internal ImmutableHashSet<TypeDesc> ExternalTypeTokens => _externalTypes.Value;
    internal ImmutableArray<AttributeDefinition> AssemblyAttributes => _assemblyAttributes.Value;

    static ImmutableArray<string> ReadStrings(EcmaModule module)
    {
        var md = module.MetadataReader;
        var strings = ImmutableArray.CreateBuilder<string>();
        for (var h = MetadataTokens.UserStringHandle(1); !h.IsNil; h = md.GetNextHandle(h))
            strings.Add(md.GetUserString(h));
        return strings.ToImmutable();
    }

    static ImmutableHashSet<TypeDesc> ReadExternalTypeTokens(EcmaModule module)
    {
        var types = ImmutableHashSet.CreateBuilder<TypeDesc>();
        foreach (var mh in module.MetadataReader.MethodDefinitions)
        {
            if (module.GetObject(mh, NotFoundBehavior.ReturnNull) is not EcmaMethod em || EcmaMethodIL.Create(em) is not { } il)
                continue;
            var reader = new ILReader(il.GetILBytes());
            while (reader.HasNext)
            {
                var op = reader.ReadILOpcode();
                if (op != ILOpcode.ldtoken) { reader.Skip(op); continue; }
                var handle = MetadataTokens.EntityHandle(reader.ReadILToken());
                if (handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification
                    && module.GetObject(handle, NotFoundBehavior.ReturnNull) is TypeDesc type)
                {
                    var definition = type.GetTypeDefinition();
                    if ((definition as MetadataType)?.Module != module) types.Add(definition);
                }
            }
        }
        return types.ToImmutable();
    }
}
