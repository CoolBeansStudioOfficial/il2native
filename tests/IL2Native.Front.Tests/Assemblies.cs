using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Canopy;
using IL2Native.Front;

namespace IL2Native.Tests;

/// <summary>
/// Fills the front end's input from assemblies and all they refer to, with .NET's own reader. A method stands for all that share its
/// type, name and number of parameters where a reference could mean any of them, so a little more counts as possible than is.
/// </summary>
sealed class Assemblies
{
    sealed record Module(MetadataReader Reader, PEReader File, int FirstType, int FirstMethod);

    readonly Dictionary<string, Module> modules = [];
    readonly Dictionary<(string Space, string Name), int> topTypes = [];
    readonly Dictionary<(int Type, string Name), int> nestedTypes = [];
    readonly List<(Module Module, TypeDefinitionHandle Handle)> types = [];
    readonly List<(Module Module, MethodDefinitionHandle Handle, bool IsVirtual)> methods = [];
    readonly Dictionary<(int Type, string Name, int Parameters), int> named = [];
    readonly List<int> bases = [];
    readonly HashSet<int> roots = [];

    readonly List<byte> code = [];

    /// <summary>A method's IL: where it begins in the IL of all methods, and what else is known of it.</summary>
    public sealed record Written(int Method, int Module, int Start, int Count, int MaxStack, bool Returns, Clause[] Clauses);

    public FrontEnd.Input Input { get; } = new();

    // The same as in the input, for whoever goes over it without rules.
    public List<Written> Bodies { get; } = [];
    public List<(int Module, int Value, int Method, int Arguments, StackKind Kind)> Tokens { get; } = [];
    public List<(int Slot, int Target)> Replacements { get; } = [];
    public IReadOnlySet<int> Roots => roots;
    public byte[] Code { get; }

    /// <summary>All methods and all IL, which say which number a row has.</summary>
    public Range<Method> AllMethods { get; }
    public Range<byte> AllCode { get; }

    public string Size => $"{modules.Count} assemblies, {Input.Method.Count:N0} methods, {Input.Body.Count:N0} bodies, {Input.Bytes.Count:N0} bytes of IL, {Input.Token.Count:N0} tokens, {Input.Replacement.Count:N0} replacements";

    /// <param name="programs">The assemblies whose public methods could be called.</param>
    /// <param name="folders">Where the assemblies they refer to are looked for.</param>
    public Assemblies(IReadOnlyList<string> programs, params string[] folders)
    {
        var pending = new Queue<string>(programs);
        while (pending.TryDequeue(out var path))
        {
            if (modules.ContainsKey(Path.GetFileNameWithoutExtension(path))) continue;
            var module = Open(path, programs.Contains(path));
            foreach (var handle in module.Reader.AssemblyReferences)
            {
                var name = module.Reader.GetString(module.Reader.GetAssemblyReference(handle).Name);
                if (folders.Select(f => Path.Combine(f, name + ".dll")).FirstOrDefault(File.Exists) is { } found) pending.Enqueue(found);
            }
        }

        var format = Opcodes.Add(Input.Opcode, Input.Number, Input.Format);
        AllMethods = Input.Method.AddRange([.. Enumerable.Range(0, methods.Count).Select(m => new Method(roots.Contains(m)))]);
        FindReplacements();
        foreach (var (number, module) in modules.Values.Index())
        {
            FindTokens(module, number);
            for (var m = 0; m < module.Reader.MethodDefinitions.Count; m++) FindBody(module.FirstMethod + m, module, number, methods[module.FirstMethod + m].Handle);
        }

        Code = [.. code];
        AllCode = Input.Bytes.AddRange(Code);
        Input.Replacement.AddRange([.. Replacements.Select(r => new Replacement(AllMethods[r.Slot], AllMethods[r.Target]))]);
        Input.Token.AddRange([.. Tokens.Select(t => new Token(t.Module, t.Value, AllMethods.At(t.Method), t.Arguments, t.Kind))]);
        foreach (var body in Bodies)
            Input.Body.Add(new(format, AllMethods[body.Method], AllCode.Part(body.Start, body.Count), Input.Clause.AddRange(body.Clauses), body.Module, body.MaxStack, body.Returns));

        foreach (var module in modules.Values) module.File.Dispose();
    }

    Module Open(string path, bool isProgram)
    {
        var file = new PEReader(new MemoryStream(File.ReadAllBytes(path)));
        var reader = file.GetMetadataReader();
        var module = new Module(reader, file, types.Count, methods.Count);
        modules.Add(Path.GetFileNameWithoutExtension(path), module);
        foreach (var handle in reader.TypeDefinitions)
        {
            var (type, name) = (reader.GetTypeDefinition(handle), reader.GetString(reader.GetTypeDefinition(handle).Name));
            if (type.GetDeclaringType() is { IsNil: false } outer) nestedTypes[(module.FirstType + MetadataTokens.GetRowNumber(outer) - 1, name)] = types.Count;
            else topTypes.TryAdd((reader.GetString(type.Namespace), name), types.Count);
            types.Add((module, handle));
            bases.Add(-1);
        }

        foreach (var handle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(handle);
            var owner = module.FirstType + MetadataTokens.GetRowNumber(method.GetDeclaringType()) - 1;
            named.TryAdd((owner, reader.GetString(method.Name), Read(reader.GetBlobReader(method.Signature)).Parameters), methods.Count);
            if (isProgram && (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public) roots.Add(methods.Count);
            methods.Add((module, handle, (method.Attributes & MethodAttributes.Virtual) != 0));
        }

        return module;
    }

    /// <summary>What a method's signature says: whether it takes an object, how many parameters it has, and what it gives.</summary>
    static (bool HasThis, int Parameters, StackKind Result) Read(BlobReader signature)
    {
        var header = signature.ReadSignatureHeader();
        if (header.IsGeneric) signature.ReadCompressedInteger();
        var count = signature.ReadCompressedInteger();
        return (header is { IsInstance: true, HasExplicitThis: false }, count, KindOf(ref signature));
    }

    static StackKind KindOf(ref BlobReader signature)
    {
        while (true)
        {
            switch (signature.ReadSignatureTypeCode())
            {
                case SignatureTypeCode.RequiredModifier or SignatureTypeCode.OptionalModifier: signature.ReadTypeHandle(); continue;
                case SignatureTypeCode.Void: return StackKind.None;
                case SignatureTypeCode.Boolean or SignatureTypeCode.Char or SignatureTypeCode.SByte or SignatureTypeCode.Byte or SignatureTypeCode.Int16
                    or SignatureTypeCode.UInt16 or SignatureTypeCode.Int32 or SignatureTypeCode.UInt32: return StackKind.Int32;
                case SignatureTypeCode.Int64 or SignatureTypeCode.UInt64: return StackKind.Int64;
                case SignatureTypeCode.IntPtr or SignatureTypeCode.UIntPtr or SignatureTypeCode.Pointer or SignatureTypeCode.FunctionPointer: return StackKind.Native;
                case SignatureTypeCode.Single or SignatureTypeCode.Double: return StackKind.Float;
                case SignatureTypeCode.ByReference: return StackKind.Reference;
                case SignatureTypeCode.String or SignatureTypeCode.Object or SignatureTypeCode.SZArray or SignatureTypeCode.Array: return StackKind.Object;
                default: return StackKind.Struct;
            }
        }
    }

    int TypeOf(Module module, EntityHandle handle)
    {
        var reader = module.Reader;
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition: return module.FirstType + MetadataTokens.GetRowNumber(handle) - 1;
            case HandleKind.TypeReference:
                var type = reader.GetTypeReference((TypeReferenceHandle)handle);
                var name = reader.GetString(type.Name);
                if (type.ResolutionScope.Kind != HandleKind.TypeReference) return topTypes.GetValueOrDefault((reader.GetString(type.Namespace), name), -1);
                return nestedTypes.GetValueOrDefault((TypeOf(module, type.ResolutionScope), name), -1);
            case HandleKind.TypeSpecification:
                var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return -1;
                blob.ReadCompressedInteger();
                return TypeOf(module, blob.ReadTypeHandle());
            default: return -1;
        }
    }

    int MethodOf(Module module, EntityHandle handle)
    {
        var reader = module.Reader;
        if (handle.Kind == HandleKind.MethodSpecification) handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
        if (handle.Kind == HandleKind.MethodDefinition) return module.FirstMethod + MetadataTokens.GetRowNumber(handle) - 1;
        if (handle.Kind != HandleKind.MemberReference) return -1;
        var member = reader.GetMemberReference((MemberReferenceHandle)handle);
        if (member.GetKind() != MemberReferenceKind.Method) return -1;
        return Named(TypeOf(module, member.Parent), reader.GetString(member.Name), Read(reader.GetBlobReader(member.Signature)).Parameters);
    }

    /// <summary>The method of a name in a type or in the nearest one above it.</summary>
    int Named(int type, string name, int parameters)
    {
        for (; type >= 0; type = bases[type])
            if (named.TryGetValue((type, name, parameters), out var found)) return found;
        return -1;
    }

    void FindReplacements()
    {
        for (var type = 0; type < types.Count; type++)
            if (types[type].Module.Reader.GetTypeDefinition(types[type].Handle).BaseType is { IsNil: false } above) bases[type] = TypeOf(types[type].Module, above);
        var seen = new HashSet<(int, int)>();
        void Add(int slot, int target)
        {
            if (slot >= 0 && target >= 0 && slot != target && seen.Add((slot, target))) Replacements.Add((slot, target));
        }

        for (var type = 0; type < types.Count; type++)
        {
            var module = types[type].Module;
            var definition = module.Reader.GetTypeDefinition(types[type].Handle);
            foreach (var own in definition.GetMethods())
            {
                var (method, number) = (module.Reader.GetMethodDefinition(own), module.FirstMethod + MetadataTokens.GetRowNumber(own) - 1);
                if ((method.Attributes & (MethodAttributes.Virtual | MethodAttributes.NewSlot)) != MethodAttributes.Virtual) continue;
                var (name, parameters) = (module.Reader.GetString(method.Name), Read(module.Reader.GetBlobReader(method.Signature)).Parameters);
                for (var above = bases[type]; above >= 0; above = bases[above])
                    if (named.TryGetValue((above, name, parameters), out var slot)) Add(slot, number);
            }

            foreach (var written in definition.GetMethodImplementations().Select(module.Reader.GetMethodImplementation))
                Add(MethodOf(module, written.MethodDeclaration), MethodOf(module, written.MethodBody));
            foreach (var implemented in definition.GetInterfaceImplementations())
            {
                var promised = TypeOf(module, module.Reader.GetInterfaceImplementation(implemented).Interface);
                if (promised < 0) continue;
                var from = types[promised].Module;
                foreach (var slot in from.Reader.GetTypeDefinition(types[promised].Handle).GetMethods())
                {
                    var method = from.Reader.GetMethodDefinition(slot);
                    Add(from.FirstMethod + MetadataTokens.GetRowNumber(slot) - 1, Named(type, from.Reader.GetString(method.Name), Read(from.Reader.GetBlobReader(method.Signature)).Parameters));
                }
            }
        }
    }

    /// <summary>A row for each token of a method or a field, and for each signature that a call may name.</summary>
    void FindTokens(Module module, int number)
    {
        var reader = module.Reader;
        void Add(EntityHandle handle, int method, (bool HasThis, int Parameters, StackKind Result) signature) =>
            Tokens.Add((number, MetadataTokens.GetToken(handle), method, signature.Parameters + (signature.HasThis ? 1 : 0), signature.Result));
        foreach (var handle in reader.MethodDefinitions) Add(handle, MethodOf(module, handle), Read(reader.GetBlobReader(reader.GetMethodDefinition(handle).Signature)));
        foreach (var handle in reader.FieldDefinitions) AddField(handle, reader.GetFieldDefinition(handle).Signature);
        foreach (var handle in reader.MemberReferences)
        {
            var member = reader.GetMemberReference(handle);
            if (member.GetKind() == MemberReferenceKind.Method) Add(handle, MethodOf(module, handle), Read(reader.GetBlobReader(member.Signature)));
            else AddField(handle, member.Signature);
        }

        for (var row = 1; row <= reader.GetTableRowCount(TableIndex.MethodSpec); row++)
        {
            var handle = MetadataTokens.MethodSpecificationHandle(row);
            var of = reader.GetMethodSpecification(handle).Method;
            Add(handle, MethodOf(module, of), Read(reader.GetBlobReader(of.Kind == HandleKind.MethodDefinition
                ? reader.GetMethodDefinition((MethodDefinitionHandle)of).Signature : reader.GetMemberReference((MemberReferenceHandle)of).Signature)));
        }

        for (var row = 1; row <= reader.GetTableRowCount(TableIndex.StandAloneSig); row++)
        {
            var handle = MetadataTokens.StandaloneSignatureHandle(row);
            if (reader.GetStandaloneSignature(handle).GetKind() == StandaloneSignatureKind.Method) Add(handle, -1, Read(reader.GetBlobReader(reader.GetStandaloneSignature(handle).Signature)));
        }

        void AddField(EntityHandle handle, BlobHandle blob)
        {
            var signature = reader.GetBlobReader(blob);
            signature.ReadSignatureHeader();
            Tokens.Add((number, MetadataTokens.GetToken(handle), -1, 0, KindOf(ref signature)));
        }
    }

    void FindBody(int method, Module module, int number, MethodDefinitionHandle handle)
    {
        var definition = module.Reader.GetMethodDefinition(handle);
        if (definition.RelativeVirtualAddress == 0 || (definition.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL) return;
        var body = module.File.GetMethodBody(definition.RelativeVirtualAddress);
        var clauses = body.ExceptionRegions.SelectMany(r => r.Kind == ExceptionRegionKind.Filter
            ? (Clause[])[new(r.FilterOffset, true), new(r.HandlerOffset, true)] : [new(r.HandlerOffset, r.Kind == ExceptionRegionKind.Catch)]).ToArray();
        var il = body.GetILBytes()!;
        Bodies.Add(new(method, number, code.Count, il.Length, body.MaxStack, Read(module.Reader.GetBlobReader(definition.Signature)).Result != StackKind.None, clauses));
        code.AddRange(il);
    }
}
