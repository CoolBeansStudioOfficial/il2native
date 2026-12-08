using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Il2Native.IL.Tests;

/// <summary>The platform layer (SPEC 2: "Nothing above the platform layer knows the target"; its definition at the top of
/// the SPEC): every host import of the runtime ([Import("il2native", ...)]) in the framework is a member of
/// Il2Native.Runtime.Platform or a class nested in it (System.Private.CoreLib/Boundary/Platform), in every library, so the
/// runtime and the libraries above reach the target only through it. Imports of other modules are a program's native
/// libraries (SPEC 9), not the platform.</summary>
static class PlatformChecks
{
    public static void Run(Checks c)
    {
        c.Section("platform layer (SPEC 2)");
        var dir = EndToEnd.FrameworkDir();
        if (dir == null) { c.Info("skipped: no framework (node tools/build-corelib.mjs)"); return; }
        int platform = 0;
        var outside = new List<string>();
        var libraries = new HashSet<string>();
        foreach (var dll in Directory.GetFiles(dir, "*.dll").Order(StringComparer.Ordinal))
        {
            using var pe = new PEReader(File.OpenRead(dll));
            if (!pe.HasMetadata) continue;
            var md = pe.GetMetadataReader();
            foreach (var mh in md.MethodDefinitions)
            {
                var m = md.GetMethodDefinition(mh);
                foreach (var ah in m.GetCustomAttributes())
                {
                    var a = md.GetCustomAttribute(ah);
                    if (AttributeName(md, a) != "Il2Native.Runtime.ImportAttribute") continue;
                    var value = a.DecodeValue(new StringOnly());
                    if (value.FixedArguments.Length < 2 || value.FixedArguments[0].Value as string != "il2native") continue;
                    var owner = md.GetTypeDefinition(m.GetDeclaringType());
                    var top = owner;
                    while (top.GetDeclaringType() is { IsNil: false } d) top = md.GetTypeDefinition(d);
                    if (md.GetString(top.Namespace) == "Il2Native.Runtime" && md.GetString(top.Name) == "Platform") platform++;
                    else outside.Add($"{Path.GetFileNameWithoutExtension(dll)}: {md.GetString(owner.Name)}.{md.GetString(m.Name)} ({value.FixedArguments[1].Value})");
                    libraries.Add(Path.GetFileNameWithoutExtension(dll));
                }
            }
        }
        c.True($"the platform layer holds the runtime's host imports ({platform} found)", platform >= 60);
        c.True("only System.Private.CoreLib declares host imports" + (libraries.Count > 1 ? ": also " + string.Join(", ", libraries.Where(l => l != "System.Private.CoreLib")) : ""),
            libraries.SetEquals(["System.Private.CoreLib"]));
        c.True("no host import outside Il2Native.Runtime.Platform" + (outside.Count > 0 ? ": " + string.Join("; ", outside.Take(8)) : ""), outside.Count == 0);
    }

    static string AttributeName(MetadataReader md, CustomAttribute a)
    {
        EntityHandle t = a.Constructor.Kind == HandleKind.MemberReference ? md.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent
            : md.GetMethodDefinition((MethodDefinitionHandle)a.Constructor).GetDeclaringType();
        return t.Kind switch
        {
            HandleKind.TypeReference => md.GetString(md.GetTypeReference((TypeReferenceHandle)t).Namespace) + "." + md.GetString(md.GetTypeReference((TypeReferenceHandle)t).Name),
            HandleKind.TypeDefinition => md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)t).Namespace) + "." + md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)t).Name),
            _ => "",
        };
    }

    /// <summary>Decodes the attribute's (string, string) arguments.</summary>
    sealed class StringOnly : ICustomAttributeTypeProvider<object?>
    {
        public object? GetPrimitiveType(PrimitiveTypeCode typeCode) => null;
        public object? GetSystemType() => null;
        public object? GetSZArrayType(object? elementType) => null;
        public object? GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => null;
        public object? GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => null;
        public object? GetTypeFromSerializedName(string name) => null;
        public PrimitiveTypeCode GetUnderlyingEnumType(object? type) => PrimitiveTypeCode.Int32;
        public bool IsSystemType(object? type) => false;
    }
}
