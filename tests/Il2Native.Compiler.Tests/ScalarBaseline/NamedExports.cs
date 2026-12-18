using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Il2Native.Compiler.Tests.ScalarBaseline;

internal static class NamedExports
{
    internal static IEnumerable<Export> Read(int module, MetadataReader metadata)
    {
        foreach (var handle in metadata.CustomAttributes)
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Parent.Kind != HandleKind.MethodDefinition ||
                attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var ctor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (ctor.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)ctor.Parent);
            if (!metadata.StringComparer.Equals(type.Name, "UnmanagedCallersOnlyAttribute") ||
                !metadata.StringComparer.Equals(type.Namespace, "System.Runtime.InteropServices") ||
                !metadata.StringComparer.Equals(ctor.Name, ".ctor")) continue;
            if (type.ResolutionScope.Kind != HandleKind.AssemblyReference) continue;
            var assembly = metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
            if (metadata.GetString(assembly.Name) is not ("System.Runtime.InteropServices" or
                "System.Runtime" or "System.Private.CoreLib")) continue;

            var blob = metadata.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1) throw new BadImageFormatException("Invalid attribute prolog");
            int fields = blob.ReadUInt16();
            string? name = null;
            for (int i = 0; i < fields; i++)
            {
                if (blob.ReadByte() != 0x53) throw new BadImageFormatException("Expected attribute field");
                byte code = blob.ReadByte();
                if (code == 0x0e && blob.ReadSerializedString() == "EntryPoint")
                    name = blob.ReadSerializedString();
                else if (code == 0x1d && blob.ReadByte() == 0x50 && blob.ReadSerializedString() == "CallConvs")
                {
                    // The native calling convention does not affect a WASM function signature.
                    int count = blob.ReadInt32();
                    if (count < -1 || count > blob.RemainingBytes) throw new BadImageFormatException("Invalid CallConvs");
                    for (int j = 0; j < count; j++) blob.ReadSerializedString();
                }
                else throw new NotSupportedException("Unknown UnmanagedCallersOnly field");
            }
            if (blob.RemainingBytes != 0) throw new BadImageFormatException("Trailing attribute bytes");
            if (!string.IsNullOrEmpty(name))
                yield return new(name, new(module, MetadataTokens.GetRowNumber((MethodDefinitionHandle)attribute.Parent)));
        }
    }
}
