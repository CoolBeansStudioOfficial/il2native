using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

// Vary heap widths without changing the executable method. This forces table
// decoding to account for layout changes before and within MethodDef.
internal static class EntryImages
{
    internal static byte[] Build(int value, bool wideHeaps, int maxStack = 1,
        bool wideStrings = false, bool wideBlobs = false,
        bool moduleInitializer = false, bool ownerInitializer = false, bool separateOwner = false,
        int emptyTypes = 0, int helpers = 0, bool neighborInitializer = false, byte[]? instructions = null,
        int locals = 0, bool initLocals = true, IntegerGraphChecks.Callee[]? callees = null, bool genericMetadata = false, byte[]? methodSpec = null, bool useNonGenericOwner = false, bool nativeLocals = false, int exceptionPadding = -1, ExceptionRegionKind exceptionKind = ExceptionRegionKind.Finally, bool intArrayFixture = false,
        int finallyChoice = -1, bool splitFinallyContinuation = false, bool thirdFinallyContinuation = false, bool unconstrainedGeneric = false, bool genericCallsHelper = false, bool genericIdentity = false, bool genericArithmetic = false, bool genericLocal = false, string entryName = "Main", bool floatLocals = false, bool doubleLocals = false)
    {
        separateOwner |= ownerInitializer || emptyTypes > 0 || neighborInitializer || genericMetadata || intArrayFixture ||
            (exceptionPadding >= 0 && exceptionKind == ExceptionRegionKind.Catch);
        TypeDefinitionHandle owner = default;
        AssemblyReferenceHandle runtime = default;
        var metadata = new MetadataBuilder();
        if (wideHeaps || wideStrings) metadata.GetOrAddString(new string('x', 65536));
        if (wideHeaps || wideBlobs) metadata.GetOrAddBlob(new byte[65536]);
        metadata.AddModule(0, metadata.GetOrAddString("Entry.exe"),
            metadata.GetOrAddGuid(new Guid("b288d46d-477a-41b4-a25b-284ed269e760")), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("Entry"), new Version(1, 0, 0, 0),
            default, default, 0, AssemblyHashAlgorithm.None);
        int moduleFirstMethod = 1;
        int mainRow = moduleFirstMethod + (moduleInitializer ? 1 : 0);
        metadata.AddTypeDefinition(0, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(moduleFirstMethod));
        if (separateOwner)
        {
            BlobHandle runtimeToken = intArrayFixture
                ? metadata.GetOrAddBlob(new byte[] { 0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a })
                : default;
            runtime = metadata.AddAssemblyReference(metadata.GetOrAddString("System.Runtime"),
                new Version(11, 0, 0, 0), default, runtimeToken, 0, default);
            var objectType = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"),
                metadata.GetOrAddString("Object"));
            if (intArrayFixture) metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"), metadata.GetOrAddString("Int32"));
            TypeDefinitionHandle AddType(string name, int firstMethod) => metadata.AddTypeDefinition(
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed,
                default, metadata.GetOrAddString(name), objectType,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(firstMethod));
            for (int i = 0; i < emptyTypes; i++) AddType($"Empty{i}", mainRow);
            owner = AddType("Owner", mainRow);
            if (neighborInitializer) AddType("Neighbor", mainRow + 1 + helpers + (ownerInitializer ? 1 : 0));
        }
        var bodies = new BlobBuilder();
        var stream = new MethodBodyStreamEncoder(bodies);
        int Body(Action<InstructionEncoder> emit, int stack, int localCount = 0, ControlFlowBuilder? flow = null, bool symbolicLocals = false)
        {
            var il = new BlobBuilder();
            var encoder = new InstructionEncoder(il, flow);
            emit(encoder);
            StandaloneSignatureHandle handle = default;
            if (localCount > 0)
            {
                var signature = new BlobBuilder();
                var slots = new BlobEncoder(signature).LocalVariableSignature(localCount);
                for (int i = 0; i < localCount; i++)
                {
                    var local = slots.AddVariable().Type();
                    if (symbolicLocals && i == 1) local.GenericMethodTypeParameter(0);
                    else if (intArrayFixture) local.SZArray().Int32();
                    else if (nativeLocals) local.IntPtr();
                    else if (floatLocals) local.Single();
                    else if (doubleLocals) local.Double();
                    else local.Int32();
                }
                handle = metadata.AddStandaloneSignature(metadata.GetOrAddBlob(signature));
            }
            return stream.AddMethodBody(encoder, maxStack: stack, localVariablesSignature: handle,
                attributes: initLocals ? MethodBodyAttributes.InitLocals : MethodBodyAttributes.None);
        }
        BlobHandle Signature(bool returnsInt, int args = 0)
        {
            var blob = new BlobBuilder();
            new BlobEncoder(blob).MethodSignature().Parameters(args,
                result => { if (returnsInt) result.Type().Int32(); else result.Void(); },
                p => { for (int i = 0; i < args; i++) p.AddParameter().Type().Int32(); });
            return metadata.GetOrAddBlob(blob);
        }
        BlobHandle CalleeSignature(IntegerGraphChecks.Callee callee)
        {
            if (callee.Types is null) return Signature(true, callee.Args);
            if (callee.Types.Length != callee.Args + 1) throw new ArgumentException("Invalid test signature");
            var blob = new BlobBuilder();
            blob.WriteByte(0);
            blob.WriteCompressedInteger(callee.Args);
            blob.WriteBytes(callee.Types);
            return metadata.GetOrAddBlob(blob);
        }
        int ReturnVoid() => Body(il => il.OpCode(ILOpCode.Ret), 0);
        int moduleInit = moduleInitializer ? ReturnVoid() : 0;
        var exceptions = exceptionPadding >= 0 ? new ControlFlowBuilder() : null;
        var mainBody = Body(il =>
        {
            if (exceptions is not null)
            {
                var tryStart = il.DefineLabel();
                var tryEnd = il.DefineLabel();
                var handlerStart = il.DefineLabel();
                var handlerEnd = il.DefineLabel();
                var filterStart = il.DefineLabel();
                var otherChoice = il.DefineLabel();
                var otherContinuation = il.DefineLabel();
                var thirdChoice = il.DefineLabel();
                var thirdContinuation = il.DefineLabel();
                il.MarkLabel(tryStart);
                for (int i = 0; i < exceptionPadding + 1; i++) il.OpCode(ILOpCode.Nop);
                if (finallyChoice >= 0)
                {
                    if (thirdFinallyContinuation)
                    {
                        il.LoadConstantI4(finallyChoice);
                        il.LoadConstantI4(2);
                        il.Branch(ILOpCode.Beq, thirdChoice);
                    }
                    il.LoadConstantI4(finallyChoice);
                    il.Branch(ILOpCode.Brtrue, otherChoice);
                    il.LoadConstantI4(2);
                    il.StoreLocal(0);
                    il.Branch(ILOpCode.Leave, handlerEnd);
                    il.MarkLabel(otherChoice);
                    il.LoadConstantI4(3);
                    il.StoreLocal(0);
                    il.Branch(ILOpCode.Leave, splitFinallyContinuation ? otherContinuation : handlerEnd);
                    if (thirdFinallyContinuation)
                    {
                        il.MarkLabel(thirdChoice);
                        il.LoadConstantI4(4);
                        il.StoreLocal(0);
                        il.Branch(ILOpCode.Leave, thirdContinuation);
                    }
                }
                else il.Branch(ILOpCode.Leave, handlerEnd);
                il.MarkLabel(tryEnd);
                il.MarkLabel(filterStart);
                if (exceptionKind == ExceptionRegionKind.Filter)
                {
                    il.OpCode(ILOpCode.Pop);
                    il.LoadConstantI4(1);
                    il.OpCode(ILOpCode.Endfilter);
                }
                il.MarkLabel(handlerStart);
                if (exceptionKind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter)
                {
                    il.OpCode(ILOpCode.Pop);
                    il.Branch(ILOpCode.Leave, handlerEnd);
                }
                else
                {
                    if (finallyChoice >= 0)
                    {
                        il.LoadLocal(0);
                        il.LoadConstantI4(10);
                        il.OpCode(ILOpCode.Mul);
                        il.LoadConstantI4(5);
                        il.OpCode(ILOpCode.Add);
                        il.StoreLocal(0);
                    }
                    il.OpCode(ILOpCode.Endfinally);
                }
                il.MarkLabel(handlerEnd);
                if (finallyChoice >= 0) il.LoadLocal(0);
                else il.LoadConstantI4(value);
                il.OpCode(ILOpCode.Ret);
                if (splitFinallyContinuation)
                {
                    il.MarkLabel(otherContinuation);
                    il.LoadLocal(0);
                    il.LoadConstantI4(100);
                    il.OpCode(ILOpCode.Add);
                    il.OpCode(ILOpCode.Ret);
                }
                if (thirdFinallyContinuation)
                {
                    il.MarkLabel(thirdContinuation);
                    il.LoadLocal(0);
                    il.LoadConstantI4(200);
                    il.OpCode(ILOpCode.Add);
                    il.OpCode(ILOpCode.Ret);
                }
                switch (exceptionKind)
                {
                    case ExceptionRegionKind.Catch:
                        var type = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"),
                            metadata.GetOrAddString("Exception"));
                        exceptions.AddCatchRegion(tryStart, tryEnd, handlerStart, handlerEnd, type);
                        break;
                    case ExceptionRegionKind.Filter:
                        exceptions.AddFilterRegion(tryStart, tryEnd, handlerStart, handlerEnd, filterStart);
                        break;
                    case ExceptionRegionKind.Fault:
                        exceptions.AddFaultRegion(tryStart, tryEnd, handlerStart, handlerEnd);
                        break;
                    default:
                        exceptions.AddFinallyRegion(tryStart, tryEnd, handlerStart, handlerEnd);
                        break;
                }
                return;
            }
            if (instructions is not null)
            {
                il.CodeBuilder.WriteBytes(instructions);
                return;
            }
            il.LoadConstantI4(value);
            il.OpCode(ILOpCode.Ret);
        }, maxStack, locals, exceptions);
        // Reserve room for a second-section header in malformed-chain tests.
        if (exceptions is not null) bodies.WriteBytes(new byte[4]);
        if (moduleInitializer) AddCctor(moduleInit);
        var entry = metadata.AddMethodDefinition(MethodAttributes.Static | MethodAttributes.Public,
            MethodImplAttributes.IL, metadata.GetOrAddString(entryName), Signature(true),
            mainBody, MetadataTokens.ParameterHandle(1));
        int ordinal = 0;
        foreach (var callee in callees ?? [])
            metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString($"Helper{ordinal++}"), CalleeSignature(callee),
                Body(il => il.CodeBuilder.WriteBytes(callee.Il), 8, callee.Locals), MetadataTokens.ParameterHandle(1));
        for (int i = 0; i < helpers; i++)
            metadata.AddMethodDefinition(MethodAttributes.Private | MethodAttributes.Static, MethodImplAttributes.IL,
                metadata.GetOrAddString($".cctor{i}"), Signature(false), ReturnVoid(), MetadataTokens.ParameterHandle(1));
        if (ownerInitializer) AddCctor(ReturnVoid());
        if (neighborInitializer) AddCctor(ReturnVoid());
        if (genericMetadata)
        {
            var name = metadata.GetOrAddString("Generic");
            var sig = metadata.GetOrAddBlob(genericIdentity
                ? new byte[] { 0x10, 1, 1, 0x1e, 0, 0x1e, 0 }
                : new byte[] { 0x10, 1, 0, 8 });
            var generic = metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Static,
                MethodImplAttributes.IL, name, sig, Body(il =>
                {
                    if (genericCallsHelper)
                        il.Call(MetadataTokens.MethodDefinitionHandle(MetadataTokens.GetRowNumber(entry) + 1));
                    else if (genericIdentity)
                    {
                        il.LoadArgument(0);
                        if (genericArithmetic)
                        {
                            il.LoadArgument(0);
                            il.OpCode(ILOpCode.Add);
                        }
                        if (genericLocal) { il.StoreLocal(1); il.LoadLocal(1); }
                    }
                    else il.LoadConstantI4(123);
                    il.OpCode(ILOpCode.Ret);
                }, genericArithmetic ? 2 : 1, genericLocal ? 2 : 0, symbolicLocals: genericLocal),
                MetadataTokens.ParameterHandle(1));
            var parameter = metadata.AddGenericParameter(generic, GenericParameterAttributes.None,
                metadata.GetOrAddString("T"), 0);
            var comparable = metadata.AddTypeReference(runtime, metadata.GetOrAddString("System"),
                metadata.GetOrAddString("IComparable"));
            if (!unconstrainedGeneric) metadata.AddGenericParameterConstraint(parameter, comparable);
            var reference = metadata.AddMemberReference(owner, name, sig);
            metadata.AddMethodSpecification(useNonGenericOwner ? entry : generic,
                metadata.GetOrAddBlob(methodSpec ?? [0x0a, 1, 8]));
            metadata.AddMethodSpecification(reference, metadata.GetOrAddBlob(new byte[] { 0x0a, 1, 10 }));
            metadata.AddMethodSpecification(generic, metadata.GetOrAddBlob(new byte[] { 0x0a, 1, 10 }));
        }
        var builder = new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.ExecutableImage),
            new MetadataRootBuilder(metadata), bodies, entryPoint: entry,
            deterministicIdProvider: _ => new BlobContentId(Guid.Empty, 1));
        var image = new BlobBuilder();
        builder.Serialize(image);
        return image.ToArray();

        MethodDefinitionHandle AddCctor(int bodyOffset) =>
            metadata.AddMethodDefinition(MethodAttributes.Private | MethodAttributes.Static |
                MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, MethodImplAttributes.IL,
                metadata.GetOrAddString(".cctor"), Signature(false), bodyOffset, MetadataTokens.ParameterHandle(1));
    }
}
