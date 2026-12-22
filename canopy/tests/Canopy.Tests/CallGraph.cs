using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace CanopyTests;

/// <summary>
/// The call graph of assemblies and of everything they refer to, as numbers. A generic method is one method, however
/// it is used. An override belongs to every method with its name and number of parameters that it can replace, so there
/// are a few more calls than really happen.
/// </summary>
sealed class CallGraph
{
    public List<string> Methods { get; } = [];

    /// <summary>For each type the type it derives from, or -1.</summary>
    public List<int> Bases { get; } = [];

    public List<int> Roots { get; } = [];
    public List<(int Caller, int Target)> Calls { get; } = [];
    public List<(int Caller, int Slot)> VirtualCalls { get; } = [];
    public List<(int Caller, int Type)> News { get; } = [];
    public List<(int Slot, int Type, int Target)> Overrides { get; } = [];

    /// <summary>For each parameter whether its method stores it, returns it or does anything else that is not known to be harmless.</summary>
    public List<bool> IsKept { get; } = [];

    /// <summary>A parameter that is given on as an argument.</summary>
    public List<(int From, int To)> Passes { get; } = [];

    sealed record Module(MetadataReader Reader, PEReader File, int FirstType, int FirstMethod);

    readonly Dictionary<string, Module> modules = [];
    readonly Dictionary<(string Space, string Name), int> topTypes = [];
    readonly Dictionary<(int Type, string Name), int> nestedTypes = [];
    readonly List<(Module Module, TypeDefinitionHandle Handle)> types = [];
    readonly List<(Module Module, MethodDefinitionHandle Handle)> methods = [];
    readonly List<int> owners = [];
    readonly List<int> firstParameter = [];
    readonly List<int> parameterCount = [];
    readonly Dictionary<(int Type, string Name, int Parameters), List<int>> named = [];
    readonly List<List<int>> interfaces = [];

    /// <param name="roots">The assemblies whose public methods are where everything begins.</param>
    /// <param name="folders">Where the assemblies they refer to are looked for.</param>
    public static CallGraph Read(IEnumerable<string> roots, params string[] folders)
    {
        var graph = new CallGraph();
        var rootNames = roots.Select(r => Path.GetFileNameWithoutExtension(r)!).ToHashSet();
        var pending = new Queue<string>(roots);
        while (pending.TryDequeue(out var path))
        {
            if (graph.modules.ContainsKey(Path.GetFileNameWithoutExtension(path))) continue;
            var module = graph.Open(path);
            foreach (var handle in module.Reader.AssemblyReferences)
            {
                var name = module.Reader.GetString(module.Reader.GetAssemblyReference(handle).Name);
                if (folders.Select(f => Path.Combine(f, name + ".dll")).FirstOrDefault(File.Exists) is { } found) pending.Enqueue(found);
            }
        }

        graph.Connect();
        for (var method = 0; method < graph.methods.Count; method++) graph.ReadBody(method);
        foreach (var name in rootNames) graph.AddRoots(graph.modules[name]);
        graph.PassToOverrides();
        foreach (var module in graph.modules.Values) module.File.Dispose();
        return graph;
    }

    Module Open(string path)
    {
        var file = new PEReader(new MemoryStream(File.ReadAllBytes(path)));
        var reader = file.GetMetadataReader();
        var module = new Module(reader, file, types.Count, methods.Count);
        modules.Add(Path.GetFileNameWithoutExtension(path), module);
        foreach (var handle in reader.TypeDefinitions)
        {
            var (type, index) = (reader.GetTypeDefinition(handle), types.Count);
            types.Add((module, handle));
            Bases.Add(-1);
            interfaces.Add([]);
            var name = reader.GetString(type.Name);
            if (type.GetDeclaringType() is { IsNil: false } outer) nestedTypes[(module.FirstType + MetadataTokens.GetRowNumber(outer) - 1, name)] = index;
            else topTypes.TryAdd((reader.GetString(type.Namespace), name), index);
        }

        foreach (var handle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(handle);
            var (name, owner) = (reader.GetString(method.Name), module.FirstType + MetadataTokens.GetRowNumber(method.GetDeclaringType()) - 1);
            var signature = reader.GetBlobReader(method.Signature);
            var header = signature.ReadSignatureHeader();
            if (header.IsGeneric) signature.ReadCompressedInteger();
            var count = signature.ReadCompressedInteger();
            if (!named.TryGetValue((owner, name, count), out var same)) named.Add((owner, name, count), same = []);
            same.Add(methods.Count);
            methods.Add((module, handle));
            Methods.Add($"{reader.GetString(reader.GetTypeDefinition(method.GetDeclaringType()).Name)}.{name}");
            owners.Add(owner);
            firstParameter.Add(IsKept.Count);
            parameterCount.Add(count + (header.IsInstance ? 1 : 0));
            for (var i = 0; i < parameterCount[^1]; i++) IsKept.Add(false);
        }

        return module;
    }

    int TypeOf(Module module, EntityHandle handle)
    {
        var reader = module.Reader;
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                return module.FirstType + MetadataTokens.GetRowNumber(handle) - 1;
            case HandleKind.TypeReference:
                var type = reader.GetTypeReference((TypeReferenceHandle)handle);
                var name = reader.GetString(type.Name);
                if (type.ResolutionScope.Kind == HandleKind.TypeReference)
                    return TypeOf(module, type.ResolutionScope) is var outer and >= 0 && nestedTypes.TryGetValue((outer, name), out var nested) ? nested : -1;
                return topTypes.GetValueOrDefault((reader.GetString(type.Namespace), name), -1);
            case HandleKind.TypeSpecification:
                var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return -1;
                blob.ReadCompressedInteger();
                return TypeOf(module, blob.ReadTypeHandle());
            default:
                return -1;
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
        if (member.Parent.Kind == HandleKind.MethodDefinition) return MethodOf(module, member.Parent);
        var signature = reader.GetBlobReader(member.Signature);
        if (signature.ReadSignatureHeader().IsGeneric) signature.ReadCompressedInteger();
        var count = signature.ReadCompressedInteger();
        var name = reader.GetString(member.Name);
        for (var type = TypeOf(module, member.Parent); type >= 0; type = Bases[type])
        {
            if (!named.TryGetValue((type, name, count), out var found)) continue;
            var wanted = reader.GetBlobBytes(member.Signature).Length;
            return found.Count == 1 ? found[0] : found.MinBy(f => Math.Abs(Bytes(f) - wanted));
        }

        return -1;

        int Bytes(int method) => methods[method].Module.Reader.GetBlobReader(Definition(method).Signature).Length;
    }

    MethodDefinition Definition(int method) => methods[method].Module.Reader.GetMethodDefinition(methods[method].Handle);

    /// <summary>Finds what each type derives from, and which methods replace which.</summary>
    void Connect()
    {
        for (var type = 0; type < types.Count; type++)
        {
            var (module, handle) = types[type];
            var definition = module.Reader.GetTypeDefinition(handle);
            if (!definition.BaseType.IsNil) Bases[type] = TypeOf(module, definition.BaseType);
            foreach (var implemented in definition.GetInterfaceImplementations())
                if (TypeOf(module, module.Reader.GetInterfaceImplementation(implemented).Interface) is var found and >= 0)
                    interfaces[type].Add(found);
        }

        var seen = new HashSet<(int, int, int)>();
        for (var type = 0; type < types.Count; type++)
        {
            var (module, handle) = types[type];
            var definition = module.Reader.GetTypeDefinition(handle);
            foreach (var implementation in definition.GetMethodImplementations().Select(module.Reader.GetMethodImplementation))
                if ((MethodOf(module, implementation.MethodDeclaration), MethodOf(module, implementation.MethodBody)) is ( >= 0, >= 0) and var (slot, body))
                    Add(slot, type, body);

            // An override also answers for what the methods it replaces answer for.
            foreach (var own in definition.GetMethods())
            {
                var method = module.FirstMethod + MetadataTokens.GetRowNumber(own) - 1;
                if ((Definition(method).Attributes & (MethodAttributes.Virtual | MethodAttributes.NewSlot)) != MethodAttributes.Virtual) continue;
                for (var above = Bases[type]; above >= 0; above = Bases[above])
                    foreach (var slot in Same(above, method).Where(IsVirtual))
                        Add(slot, type, method);
            }

            foreach (var promised in interfaces[type])
            {
                var (from, first) = (types[promised].Module, types[promised].Handle);
                foreach (var slot in from.Reader.GetTypeDefinition(first).GetMethods().Select(m => from.FirstMethod + MetadataTokens.GetRowNumber(m) - 1))
                    for (var from2 = type; from2 >= 0; from2 = Bases[from2])
                        if (Same(from2, slot) is { Count: > 0 } answers)
                        {
                            foreach (var answer in answers) Add(slot, type, answer);
                            break;
                        }
            }
        }

        void Add(int slot, int type, int method)
        {
            if (slot != method && seen.Add((slot, type, method))) Overrides.Add((slot, type, method));
        }

        IReadOnlyList<int> Same(int type, int method)
        {
            var isInstance = (Definition(method).Attributes & MethodAttributes.Static) == 0 ? 1 : 0;
            var name = methods[method].Module.Reader.GetString(Definition(method).Name);
            return named.GetValueOrDefault((type, name, parameterCount[method] - isInstance)) ?? [];
        }
    }

    bool IsVirtual(int method) => (Definition(method).Attributes & MethodAttributes.Virtual) != 0;

    void AddRoots(Module module)
    {
        foreach (var handle in module.Reader.MethodDefinitions)
        {
            var method = module.Reader.GetMethodDefinition(handle);
            var type = module.Reader.GetTypeDefinition(method.GetDeclaringType());
            if ((type.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public && (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public)
                Roots.Add(module.FirstMethod + MetadataTokens.GetRowNumber(handle) - 1);
        }
    }

    static readonly OpCode[] Codes = [.. typeof(OpCodes).GetFields().Select(f => (OpCode)f.GetValue(null)!)];
    static readonly ImmutableDictionary<int, OpCode> ByValue = Codes.ToImmutableDictionary(c => (int)(ushort)c.Value);

    /// <summary>
    /// Follows arguments through the evaluation stack. Wherever the instructions could come from somewhere else, the
    /// stack is taken to hold nothing that is known.
    /// </summary>
    void ReadBody(int method)
    {
        var (module, handle) = methods[method];
        var definition = module.Reader.GetMethodDefinition(handle);
        var name = module.Reader.GetString(definition.Name);
        if (name != ".cctor" && named.TryGetValue((owners[method], ".cctor", 0), out var initializer)) Calls.Add((method, initializer[0]));
        if (definition.RelativeVirtualAddress == 0)
        {
            // What has no body here may do anything. A slot without one only does what its overrides do.
            if (!IsVirtual(method)) for (var i = 0; i < parameterCount[method]; i++) IsKept[firstParameter[method] + i] = true;
            return;
        }

        var il = module.File.GetMethodBody(definition.RelativeVirtualAddress).GetILReader();
        var stack = new Stack<int>();
        while (il.RemainingBytes > 0)
        {
            var value = (int)il.ReadByte();
            if (value == 0xFE) value = 0xFE00 | il.ReadByte();
            var code = ByValue[value];
            var token = 0;
            var number = -1;
            switch (code.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI: il.ReadByte(); break;
                case OperandType.ShortInlineVar: number = il.ReadByte(); break;
                case OperandType.InlineVar: number = il.ReadUInt16(); break;
                case OperandType.InlineI8 or OperandType.InlineR: il.ReadInt64(); break;
                case OperandType.InlineSwitch: for (var n = il.ReadInt32(); n > 0; n--) il.ReadInt32(); break;
                default: token = il.ReadInt32(); break;
            }

            if (value is >= 0x02 and <= 0x05) number = value - 0x02;
            if (value is >= 0x02 and <= 0x05 or 0x0E or 0xFE09)
            {
                stack.Push(firstParameter[method] + number);
                continue;
            }

            // An argument whose address is taken or that is written may be anything.
            if (value is 0x0F or 0x10 or 0xFE0A or 0xFE0B) IsKept[firstParameter[method] + number] = true;
            if (code.OperandType == OperandType.InlineMethod)
            {
                Use(method, value, MethodOf(module, (EntityHandle)MetadataTokens.Handle(token)), stack, Arguments(module, (EntityHandle)MetadataTokens.Handle(token)));
                continue;
            }

            // Stores, returns and copies keep the value, and so does what this reader does not follow. Reading a field,
            // testing and comparing do not.
            var isHarmless = value is 0x25 or 0x26 or 0x7B or 0x7C or 0x8E or (>= 0x90 and <= 0x9A) or 0x75 or 0x14 || code.FlowControl == FlowControl.Cond_Branch
                || (value is >= 0xFE01 and <= 0xFE05);
            for (var i = Pops(code); i > 0; i--)
                if (stack.TryPop(out var used) && used >= 0 && !isHarmless && !(value == 0x7D && i == 1))
                    IsKept[used] = true;
            for (var i = Pushes(code); i > 0; i--) stack.Push(-1);
            if (code.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw) stack.Clear();
        }
    }

    (int Count, bool HasResult) Arguments(Module module, EntityHandle handle)
    {
        var reader = module.Reader;
        if (handle.Kind == HandleKind.MethodSpecification) handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
        var signature = reader.GetBlobReader(handle.Kind == HandleKind.MethodDefinition
            ? reader.GetMethodDefinition((MethodDefinitionHandle)handle).Signature : reader.GetMemberReference((MemberReferenceHandle)handle).Signature);
        var header = signature.ReadSignatureHeader();
        if (header.IsGeneric) signature.ReadCompressedInteger();
        var count = signature.ReadCompressedInteger() + (header.IsInstance ? 1 : 0);
        return (count, signature.ReadSignatureTypeCode() != SignatureTypeCode.Void);
    }

    void Use(int method, int code, int target, Stack<int> stack, (int Count, bool HasResult) call)
    {
        var (isNew, isPointer) = (code == 0x73, code is 0xFE06 or 0xFE07);
        if (target >= 0)
        {
            if (code is 0x6F or 0xFE07 && IsVirtual(target)) VirtualCalls.Add((method, target));
            else Calls.Add((method, target));
            if (isNew) News.Add((method, owners[target]));
        }

        if (isPointer)
        {
            if (code == 0xFE07) stack.TryPop(out _);
            stack.Push(-1);
            return;
        }

        for (var i = call.Count - 1; i >= (isNew ? 1 : 0); i--)
        {
            if (!stack.TryPop(out var used) || used < 0) continue;
            if (target >= 0 && i < parameterCount[target]) Passes.Add((used, firstParameter[target] + i));
            else IsKept[used] = true;
        }

        if (isNew || call.HasResult) stack.Push(-1);
    }

    /// <summary>What a slot is given, every method that may answer for it is given.</summary>
    void PassToOverrides()
    {
        foreach (var (slot, target) in Overrides.Select(o => (o.Slot, o.Target)).Distinct())
            for (var i = 0; i < Math.Min(parameterCount[slot], parameterCount[target]); i++)
                Passes.Add((firstParameter[slot] + i, firstParameter[target] + i));
    }

    static int Pops(OpCode code) => code.StackBehaviourPop switch
    {
        StackBehaviour.Pop0 => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref or StackBehaviour.Varpop => 1,
        StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8
            or StackBehaviour.Popref_popi_popref or StackBehaviour.Popref_popi_pop1 or StackBehaviour.Popi_popi_popi => 3,
        _ => 2,
    };

    static int Pushes(OpCode code) => code.StackBehaviourPush switch
    {
        StackBehaviour.Push0 or StackBehaviour.Varpush => 0,
        StackBehaviour.Push1_push1 => 2,
        _ => 1,
    };
}
