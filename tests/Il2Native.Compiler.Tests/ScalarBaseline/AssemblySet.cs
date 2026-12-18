using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Il2Native.Compiler.Tests.ScalarBaseline;

// No probing or loading assemblies into the host runtime. Each compilation binds its own inputs.
internal sealed class AssemblySet : IDisposable
{
    private readonly List<PEReader> images = [];
    private readonly Dictionary<string, int> identities = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int Module, int Token), Definition> resolved = [];
    private readonly Dictionary<(int Module, int Token), FieldId> fields = [];
    private readonly Dictionary<int, Dictionary<(string Namespace, string Name), TypeDefinitionHandle>> types = [];
    internal int Root { get; }
    internal PEReader this[int index] => images[index];

    internal AssemblySet(Stream root, Stream[] references)
    {
        try
        {
            var inputs = new List<(string Name, PEReader Image)>();
            foreach (var stream in references.Prepend(root))
            {
                var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
                images.Add(pe);
                var reader = pe.GetMetadataReader();
                if (!reader.IsAssembly) throw new NotSupportedException("Standalone netmodule");
                inputs.Add((reader.GetAssemblyDefinition().GetAssemblyName().FullName, pe));
            }
            var primary = images[0];
            inputs.Sort((x, y) => StringComparer.Ordinal.Compare(x.Name, y.Name));
            for (int i = 0; i < inputs.Count; i++)
                if (!identities.TryAdd(inputs[i].Name, i))
                    throw new BadImageFormatException($"Duplicate assembly identity: {inputs[i].Name}");
            for (int i = 0; i < inputs.Count; i++) images[i] = inputs[i].Image;
            Root = images.IndexOf(primary);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var image in images) image.Dispose();
    }

    internal Definition Resolve(int module, int token)
    {
        int row = token & 0xffffff;
        var source = images[module].GetMetadataReader();
        if (row == 0) throw new BadImageFormatException("Nil method token");
        if (token >> 24 == 6)
        {
            if (row > source.MethodDefinitions.Count) throw new BadImageFormatException("Invalid MethodDef");
            return new(module, row);
        }
        if (token >> 24 != 10) throw new NotSupportedException($"Method token 0x{token:X8}");
        if (resolved.TryGetValue((module, token), out var known)) return known;
        var reference = source.GetMemberReference(MetadataTokens.MemberReferenceHandle(row));
        var (target, owner, identity) = ResolveOwner(source, reference);
        var reader = images[target].GetMetadataReader();
        string member = source.GetString(reference.Name);
        // The accepted primitive signatures contain no module-relative type tokens.
        // Import validates that restriction before the call can enter the IR.
        byte[] signature = source.GetBlobBytes(reference.Signature);
        Definition? match = null;
        foreach (var handle in reader.GetTypeDefinition(owner).GetMethods())
        {
            var method = reader.GetMethodDefinition(handle);
            if (!reader.StringComparer.Equals(method.Name, member) ||
                !signature.AsSpan().SequenceEqual(reader.GetBlobBytes(method.Signature))) continue;
            if (match.HasValue) throw new BadImageFormatException($"Ambiguous method {member} in {identity}");
            match = new(target, MetadataTokens.GetRowNumber(handle));
        }
        return resolved[(module, token)] = match ?? throw new MissingMethodException($"{member} in {identity}");
    }

    internal FieldId ResolveField(int module, int token)
    {
        int row = token & 0xffffff;
        var source = images[module].GetMetadataReader();
        if (row == 0) throw new BadImageFormatException("Nil field token");
        if (token >> 24 == 4)
        {
            if (row > source.FieldDefinitions.Count) throw new BadImageFormatException("Invalid FieldDef");
            return new(module, row);
        }
        if (token >> 24 != 10) throw new NotSupportedException($"Field token 0x{token:X8}");
        if (fields.TryGetValue((module, token), out var known)) return known;
        var reference = source.GetMemberReference(MetadataTokens.MemberReferenceHandle(row));
        var (target, owner, identity) = ResolveOwner(source, reference);
        var reader = images[target].GetMetadataReader();
        string member = source.GetString(reference.Name);
        byte[] signature = source.GetBlobBytes(reference.Signature);
        FieldId? match = null;
        foreach (var handle in reader.GetTypeDefinition(owner).GetFields())
        {
            var field = reader.GetFieldDefinition(handle);
            if (!reader.StringComparer.Equals(field.Name, member) ||
                !signature.AsSpan().SequenceEqual(reader.GetBlobBytes(field.Signature))) continue;
            if (match.HasValue) throw new BadImageFormatException($"Ambiguous field {member} in {identity}");
            match = new(target, MetadataTokens.GetRowNumber(handle));
        }
        return fields[(module, token)] = match ?? throw new MissingFieldException($"{member} in {identity}");
    }

    private (int Module, TypeDefinitionHandle Owner, string Identity) ResolveOwner(
        MetadataReader source, MemberReference reference)
    {
        if (reference.Parent.Kind != HandleKind.TypeReference)
            throw new NotSupportedException($"MemberRef on {reference.Parent.Kind}");
        var type = source.GetTypeReference((TypeReferenceHandle)reference.Parent);
        var nested = new Stack<string>();
        while (type.ResolutionScope.Kind == HandleKind.TypeReference)
        {
            if (nested.Count >= source.TypeReferences.Count)
                throw new BadImageFormatException("Cyclic nested TypeRef");
            nested.Push(source.GetString(type.Name));
            type = source.GetTypeReference((TypeReferenceHandle)type.ResolutionScope);
        }
        if (type.ResolutionScope.Kind != HandleKind.AssemblyReference)
            throw new NotSupportedException($"TypeRef scope {type.ResolutionScope.Kind}");
        var assembly = source.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
        string identity = assembly.GetAssemblyName().FullName;
        if (!identities.TryGetValue(identity, out int target))
            throw new FileNotFoundException($"Missing IL assembly: {identity}", identity);
        var reader = images[target].GetMetadataReader();
        if (!types.TryGetValue(target, out var index))
        {
            index = [];
            foreach (var handle in reader.TypeDefinitions)
            {
                var definition = reader.GetTypeDefinition(handle);
                if (definition.IsNested) continue;
                if (!index.TryAdd((reader.GetString(definition.Namespace), reader.GetString(definition.Name)), handle))
                    throw new BadImageFormatException($"Duplicate type in {identity}");
            }
            types.Add(target, index);
        }
        var key = (source.GetString(type.Namespace), source.GetString(type.Name));
        if (!index.TryGetValue(key, out var owner))
            throw new TypeLoadException($"Missing {key.Item1}.{key.Item2} in {identity}");
        while (nested.TryPop(out var name))
        {
            var children = reader.GetTypeDefinition(owner).GetNestedTypes();
            owner = children.SingleOrDefault(h => reader.StringComparer.Equals(reader.GetTypeDefinition(h).Name, name));
            if (owner.IsNil) throw new TypeLoadException($"Missing nested type {name} in {identity}");
        }
        return (target, owner, identity);
    }
}
