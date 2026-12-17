using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

// Vary heap widths without changing the executable method. This forces table
// decoding to account for layout changes before and within MethodDef.
internal static class EntryImages
{
    internal static byte[] Build(int value, bool wideHeaps, int maxStack = 1,
        bool wideStrings = false, bool wideBlobs = false)
    {
        var metadata = new MetadataBuilder();
        if (wideHeaps || wideStrings) metadata.GetOrAddString(new string('x', 65536));
        if (wideHeaps || wideBlobs) metadata.GetOrAddBlob(new byte[65536]);
        metadata.AddModule(0, metadata.GetOrAddString("Entry.exe"),
            metadata.GetOrAddGuid(new Guid("b288d46d-477a-41b4-a25b-284ed269e760")), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Entry"), new Version(1, 0, 0, 0),
            default, default, 0, AssemblyHashAlgorithm.None);
        metadata.AddTypeDefinition(0, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var code = new BlobBuilder();
        var instructions = new InstructionEncoder(code);
        instructions.LoadConstantI4(value);
        instructions.OpCode(ILOpCode.Ret);
        var bodies = new BlobBuilder();
        var offset = new MethodBodyStreamEncoder(bodies).AddMethodBody(instructions, maxStack: maxStack);
        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature().Parameters(0, r => r.Type().Int32(), _ => { });
        var entry = metadata.AddMethodDefinition(MethodAttributes.Static | MethodAttributes.Public,
            MethodImplAttributes.IL, metadata.GetOrAddString("Main"), metadata.GetOrAddBlob(signature),
            offset, MetadataTokens.ParameterHandle(1));
        var builder = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage),
            new MetadataRootBuilder(metadata), bodies, entryPoint: entry,
            deterministicIdProvider: _ => new BlobContentId(Guid.Empty, 1));
        var image = new BlobBuilder();
        builder.Serialize(image);
        return image.ToArray();
    }
}
