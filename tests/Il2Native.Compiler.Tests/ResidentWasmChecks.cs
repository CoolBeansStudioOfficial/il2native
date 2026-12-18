using System.Diagnostics;
using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text.Json;
using Il2Native.Compiler;
using Il2Native.Compiler.Resident;

internal static class ResidentWasmChecks
{
    private sealed record Case(int Expected, uint Status, byte[] Bytes, int Fault, bool Library, ResidentDiagnostic? Diagnostic);

    private static PEReader OpenRuntimeAssembly(Type phaseType, string requiredName)
    {
        var assembly = phaseType.Assembly;
        if (assembly.GetName().Name != requiredName)
            throw new Exception($"{phaseType.Name} executes in {assembly.GetName().Name}, not {requiredName}");
        return new PEReader(File.OpenRead(assembly.Location));
    }

    internal static void CheckEncoderInputs()
    {
        if (typeof(Il2Native.Compiler.Tests.ScalarBaseline.BaselineCompilation).Assembly == typeof(ResidentCompiler).Assembly)
            throw new Exception("The independent scalar baseline must not ship in the resident compiler assembly");
        using var independent = OpenRuntimeAssembly(typeof(ResidentWasm), "Il2Native.Compiler.Wasm");
        var metadata = independent.GetMetadataReader();
        static HashSet<string> References(MetadataReader module) => module.AssemblyReferences
            .Select(h => module.GetString(module.GetAssemblyReference(h).Name))
            .Where(name => name.StartsWith("Il2Native.", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        const string primitives = "Il2Native.Compiler.Contracts";
        const string scanContract = "Il2Native.Compiler.ScanContract", lowContract = "Il2Native.Compiler.LowContract";
        if (!References(metadata).SetEquals([primitives, lowContract]) ||
            !metadata.TypeDefinitions.Any(handle => metadata.GetString(metadata.GetTypeDefinition(handle).Name) == "ResidentWasm"))
            throw new Exception("The WASM emitter may see only primitives and the low IR contract");
        using var runner = OpenRuntimeAssembly(typeof(PeBatch), "Il2Native.Compiler");
        if (!References(runner.GetMetadataReader()).SetEquals([primitives, scanContract, lowContract,
            "Il2Native.Compiler.Wasm", "Il2Native.Compiler.Middle", "Il2Native.Compiler.Front"]))
            throw new Exception("The resident runner must invoke the separately compiled phases");
        var composition = runner.GetMetadataReader();
        if (typeof(WasmTarget).Assembly != typeof(ResidentWasm).Assembly ||
            composition.TypeReferences.Any(h => composition.GetString(composition.GetTypeReference(h).Name) is "FeaturePolicy" or "WasmLayout" or "ResidentWasm"))
            throw new Exception("Only the actual WASM backend may interpret its feature policy or layout");
        using var middle = OpenRuntimeAssembly(typeof(ResidentFreeze), "Il2Native.Compiler.Middle");
        var semantic = middle.GetMetadataReader();
        if (!References(semantic).SetEquals([primitives, scanContract, lowContract]) ||
            !new[] { "EntryClosure", "EntryGraphPublication", "DeclarationScan", "ResidentFreeze", "ResidentSolution", "MemoryPlacement", "RegisterPlan" }.All(type =>
                semantic.TypeDefinitions.Any(h => semantic.GetString(semantic.GetTypeDefinition(h).Name) == type)))
            throw new Exception("Freeze, solution and lowering must compile against shared contracts alone");
        using var front = OpenRuntimeAssembly(typeof(MetadataRows), "Il2Native.Compiler.Front");
        var importer = front.GetMetadataReader();
        if (!References(importer).SetEquals([primitives, scanContract]) ||
            !new[] { "MetadataRows", "IntegerGraph", "MemberBinding", "TemplateImporter", "IByteSlice" + "`1" }.All(type =>
                importer.TypeDefinitions.Any(h => importer.GetString(importer.GetTypeDefinition(h).Name) == type)))
            throw new Exception("The IL importer may see only primitives and the scan contract");
        foreach (var (type, name) in new[] { (typeof(LowStorage), lowContract), (typeof(SsaStorage), scanContract) })
        {
            using var boundary = OpenRuntimeAssembly(type, name);
            if (!References(boundary.GetMetadataReader()).SetEquals([primitives]))
                throw new Exception("The scan and low IR contracts must not know about each other");
        }
        foreach (var module in new[] { metadata, semantic })
            if (module.TypeReferences.Any(h => module.GetString(module.GetTypeReference(h).Namespace)
                .StartsWith("System.Reflection.Metadata", StringComparison.Ordinal)))
                throw new Exception("IL metadata APIs are reserved for the front end");
        if (metadata.TypeReferences.Any(h => metadata.GetString(metadata.GetTypeReference(h).Name) == "IQueueWords" + "`1"))
            throw new Exception("The WASM encoder may not acquire a compiler work queue");
        if (typeof(LowFunctions<uint, ScalarWords>).GetMethods(
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.DeclaredOnly).Any(m => m.Name is not ("Load" or "get_Capacity")))
            throw new Exception("The WASM function source may not expose a write capability");
        // The linker must reject a detached or overlapping fragment range
        // without ever receiving the low module or the IL input.
        Span<uint> linkStatus = stackalloc uint[2];
        uint[] fragments = [0, 40, 9, 14, 14, 20, 21, 26, 27, 32, 33, 40];
        var moduleBytes = new ScalarWords(new uint[64], 0, 64);
        ResidentWasm.Link(moduleBytes, fragments, new(false, 1, null, 32768, 32768, false, false, false), linkStatus);
        if (linkStatus[0] != ResidentWasm.InvalidFragments || linkStatus[1] != 0)
            throw new Exception("An overlapping section range was published");

        var words = new ScalarWords([], 0, 0);
        (uint Cli, uint Mode)[] storage =
        [
            (SsaStorage.Void, LowStorage.NoValue),
            (SsaStorage.Boolean, LowStorage.Truncate8Zero),
            (SsaStorage.Char, LowStorage.Truncate16Zero),
            (SsaStorage.I1, LowStorage.Truncate8Signed),
            (SsaStorage.U1, LowStorage.Truncate8Zero),
            (SsaStorage.I2, LowStorage.Truncate16Signed),
            (SsaStorage.U2, LowStorage.Truncate16Zero),
            (SsaStorage.U4, LowStorage.Identity),
            (SsaStorage.U8, LowStorage.UnsignedWide),
            (SsaStorage.R4, LowStorage.RoundToSingle),
            (SsaStorage.R8, LowStorage.Double),
            (SsaStorage.IntArray, LowStorage.Reference)
        ];
        foreach (var (cli, mode) in storage)
            if (RegisterPlan.NormalizeStorage(words, cli, false) != mode ||
                RegisterPlan.NormalizeStorage(words, cli, true) != mode)
                throw new Exception("Storage type did not lower to the expected target-neutral action");
        if (RegisterPlan.NormalizeStorage(words, SsaStorage.NativeUInt, false) != LowStorage.Identity ||
            RegisterPlan.NormalizeStorage(words, SsaStorage.NativeUInt, true) != LowStorage.UnsignedWide)
            throw new Exception("Native integer storage lost its bound pointer width");
        foreach (bool native64 in new[] { false, true })
        foreach (uint width in new uint[] { 1, 2, 4 })
        {
            uint low = width == 1 || width == 4 && !native64 ? 0x80000000u : 0u;
            uint high = low == 0 ? 0x80000000u : uint.MaxValue;
            var signed = new ConditionalFaults<uint>(LowNumeric.DivideByZero, LowNumeric.Overflow, low, high, uint.MaxValue);
            var unsigned = signed with { PairFault = 0 };
            foreach (uint kind in new uint[] { ResidentOps.Divide, ResidentOps.Remainder })
                if (ArithmeticChecks.Division(words, kind, width, native64) != signed ||
                    ArithmeticChecks.Division(words, kind + 1, width, native64) != unsigned)
                    throw new Exception("Incorrect ordered signed or unsigned division guards");
        }
        if (ArithmeticChecks.Division(words, ResidentOps.Divide, ResidentOps.SingleStack, false).ZeroFault != 0 ||
            ArithmeticChecks.Division(words, ResidentOps.Divide, ResidentOps.FloatStack, true).PairFault != 0)
            throw new Exception("IEEE division must not have managed integer guards");
        var input = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Library.dll"));
        var program = PeBatch.Pack([input], target: new WasmTarget().Bind()).WebGpuProgram();
        var reference = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Bridge.dll"));
        VerifyModuleVersions(input, reference);
        foreach (var rowProgram in new[]
        {
            program,
            PeBatch.Pack([input], target: new WasmTarget(AddressWidth.Bits64).Bind()).WebGpuProgram(),
            PeBatch.Link(input, [reference], new WasmTarget().Bind()).WebGpuProgram(),
            PeBatch.Link(input, [reference], new WasmTarget(AddressWidth.Bits64).Bind()).WebGpuProgram()
        })
        {
            ResidentPipelineChecks.Verify(rowProgram);
            var slotNames = rowProgram.Slots.ToDictionary(slot => slot.Id, slot => slot.Name);
            var emitter = rowProgram.Dispatches.Single(d => d.Buffers.Any(id => slotNames[id] == "encoded") && d.Update == -1);
            var kernel = rowProgram.Kernels[emitter.Kernel];
            int frozenAt = Array.FindIndex(rowProgram.Dispatches, step =>
                step.Buffers.Skip(rowProgram.Kernels[step.Kernel].InputWidths.Length)
                    .Any(id => slotNames[id] == "frozen"));
            int originsAt = Array.FindIndex(rowProgram.Dispatches, step =>
                step.Buffers.Skip(rowProgram.Kernels[step.Kernel].InputWidths.Length)
                    .Any(id => slotNames[id] == "diagnosticOrigins"));
            if (originsAt < 0 || frozenAt <= originsAt ||
                rowProgram.Dispatches.Skip(frozenAt).Any(step => rowProgram.Kernels[step.Kernel].UsesArena))
                throw new Exception("No phase from Program freeze onward may access the input assembly arena");
            if (kernel.UsesArena ||
                !emitter.Buffers.Take(kernel.InputWidths.Length).Select(id => slotNames[id])
                    .SequenceEqual(["registers", "exports", "lowered"]) ||
                !emitter.Buffers.Skip(kernel.InputWidths.Length).Select(id => slotNames[id])
                    .SequenceEqual(["modules", "encoded"]))
                throw new Exception("WASM encoding must receive only the verified low module");
        }
        WasmTarget alternative = new(InitialPages: 3, MaximumPages: 5, Exceptions: FeaturePolicy.Required,
            StackBase: 65536, StackBytes: 8192, BulkMemory: FeaturePolicy.Required);
        ResidentPipelineChecks.VerifyBackendPolicyIsolation(program,
            PeBatch.Pack([input], target: alternative.Bind()).WebGpuProgram());
        ResidentPipelineChecks.RejectHiddenPlannerInput(program);
        ResidentPipelineChecks.VerifyAttemptIsolation();
        int output = program.Slots.Single(slot => slot.Name == "modules").Id;
        var dispatch = program.Dispatches.Single(d => d.Buffers.Contains(output) && d.Update == -1);
        int Slot(string name) => program.Slots.Single(slot => slot.Name == name).Id;
        int Producer(int slot) => Array.FindIndex(program.Dispatches, d =>
            d.Buffers.Skip(program.Kernels[d.Kernel].InputWidths.Length).Contains(slot));
        bool Uses(int index, int slot) => index >= 0 && program.Dispatches[index].Buffers
            .Take(program.Kernels[program.Dispatches[index].Kernel].InputWidths.Length).Contains(slot);
        int frozen = Slot("frozen"), freezeIndex = Producer(frozen);
        int graph = Slot("graph"), closure = Slot("closure"), liveness = Producer(Slot("live"));
        if (freezeIndex <= Producer(closure) || !Uses(freezeIndex, closure) || !Uses(freezeIndex, graph) ||
            program.Kernels[program.Dispatches[freezeIndex].Kernel].UsesArena ||
            liveness <= freezeIndex || !Uses(liveness, frozen) || Uses(liveness, closure))
            throw new Exception("Liveness must consume the device-side freeze, not the unfinished scan");
        int solved = Slot("solution");
        int lowered = Slot("lowered");
        int jobs = Slot("jobs"), planIndex = Producer(jobs);
        int solverIndex = Array.FindIndex(program.Dispatches,
            d => d.Buffers.Skip(program.Kernels[d.Kernel].InputWidths.Length).Contains(solved));
        int lowerIndex = Array.FindIndex(program.Dispatches,
            d => d.Buffers.Skip(program.Kernels[d.Kernel].InputWidths.Length).Contains(lowered));
        if (solverIndex <= liveness || !Uses(solverIndex, frozen) || Uses(solverIndex, closure) ||
            planIndex <= solverIndex || !Uses(planIndex, solved) ||
            lowerIndex <= planIndex || !Uses(lowerIndex, jobs) || !Uses(lowerIndex, frozen) || Uses(lowerIndex, closure) ||
            !program.Dispatches[lowerIndex].Buffers.Take(program.Kernels[program.Dispatches[lowerIndex].Kernel].InputWidths.Length).Contains(solved) ||
            dispatch.Buffers.Contains(solved))
            throw new Exception("Semantic proofs must flow through lowering, not straight to the encoder");
    }

    private static void VerifyModuleVersions(byte[] root, byte[] reference)
    {
        foreach (var (first, second) in new[] { (root, reference), (reference, root) })
        {
            var arena = PeBatch.Link(first, [second], new WasmTarget().Bind()).Bytes;
            var bundle = new ScalarSlice(PeBatch.Image(arena.Span, 0));
            var images = new[] { first, second };
            for (int slot = 0; slot < images.Length; slot++)
            {
                ImageCatalog.Record<uint> record = default;
                ImageCatalog.Decode(default(ScalarWords), bundle, images.Length, (uint)slot, record);
                uint[] expected = ExpectedModuleVersion(images[slot]);
                var version = record[ImageCatalog.Version..ImageCatalog.ModuleName];
                if (!version.SequenceEqual(expected))
                    throw new Exception("Module identity must be independent of the input directory slot");
            }
        }
    }

    private static uint[] ExpectedModuleVersion(byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image));
        var reader = pe.GetMetadataReader();
        var guid = reader.GetGuid(reader.GetModuleDefinition().Mvid).ToByteArray();
        return [1, .. Enumerable.Range(0, 4).Select(word =>
            BinaryPrimitives.ReadUInt32LittleEndian(guid.AsSpan(word * 4)))];
    }

    private static object ModuleVersionVectors()
    {
        byte[] root = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Library.dll"));
        byte[] reference = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Bridge.dll"));
        var fixture = PeBatch.LinkBatch([[root, reference], [reference, root]], new WasmTarget().Bind());
        var plan = fixture.WebGpuProgram();
        var slot = plan.Slots.Single(s => s.Name == "catalog");
        var dispatch = plan.Dispatches.Single(s => s.Buffers.SequenceEqual([slot.Id]));
        return new { shader = plan.Kernels[dispatch.Kernel], arena = fixture.Bytes.ToArray(), fixture.Count,
            stride = ImageCatalog.Width, first = ImageCatalog.Version,
            expected = new[] { root, reference, reference, root }.Select(ExpectedModuleVersion).ToArray() };
    }

    private static byte[] Entry(Func<int> program)
    {
        byte[] image = File.ReadAllBytes(typeof(ArrayPrograms).Assembly.Location);
        using var pe = new PEReader(new MemoryStream(image));
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(pe.PEHeaders.CorHeaderStartOffset + 20),
            program.Method.MetadataToken);
        return image;
    }

    private static IEnumerable<(byte[] Image, int Narrow, int Wide)> NativeConversions()
    {
        foreach (var (value, shortInput) in new[] { (-1L, true), (0x180000000L, false) })
        foreach (bool signedNative in new[] { false, true })
        foreach (bool signedResult in new[] { false, true })
        {
            var raw = new List<byte>();
            raw.Add(shortInput ? (byte)0x20 : (byte)0x21);
            for (int i = 0; i < (shortInput ? 4 : 8); i++) raw.Add(unchecked((byte)(value >> (i * 8))));
            raw.AddRange([(byte)(signedNative ? 0xd3 : 0xe0), 0x0a, 0x06, (byte)(signedResult ? 0x6a : 0x6e),
                0x1f, 32, 0x63, 0x69, 0x2a]); // Expose the converted high 32 bits.

            var oracle = new DynamicMethod("NativeConversion", typeof(int), Type.EmptyTypes);
            var il = oracle.GetILGenerator();
            if (shortInput) il.Emit(OpCodes.Ldc_I4, (int)value); else il.Emit(OpCodes.Ldc_I8, value);
            il.Emit(signedNative ? OpCodes.Conv_I : OpCodes.Conv_U);
            il.DeclareLocal(typeof(nint));
            il.Emit(OpCodes.Stloc_0);
            il.Emit(OpCodes.Ldloc_0);
            il.Emit(signedResult ? OpCodes.Conv_I8 : OpCodes.Conv_U8);
            il.Emit(OpCodes.Ldc_I4, 32);
            il.Emit(OpCodes.Shr_Un);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ret);
            int native = oracle.CreateDelegate<Func<int>>()();
            int narrow = signedResult && unchecked((int)value) < 0 ? -1 : 0;
            int wide = shortInput && !signedNative ? 0 : (int)(value >> 32);
            if (native != (IntPtr.Size == 4 ? narrow : wide))
                throw new Exception($"Native conversion formula disagreed with .NET: {value}, {signedNative}, {signedResult}, {native}");
            yield return (EntryImages.Build(0, false, maxStack: 2, instructions: raw.ToArray(), locals: 1, nativeLocals: true), narrow, wide);
        }
    }

    private static IEnumerable<(byte[] Image, int Narrow, int Wide)> NativeArithmetic()
    {
        const int BothNative = 0, LeftI32 = 1, RightI32 = 2, NativeShiftCount = 3;
        (OpCode Op, long Left, long Right, bool Unary, bool Shift, bool High, int Narrow, int Wide, int Form)[] cases =
        [
            (OpCodes.Add, 0x17fffffffL, 1, false, false, true, -1, 1, BothNative),
            (OpCodes.Sub, 0x180000000L, 1, false, false, true, 0, 1, BothNative),
            (OpCodes.Mul, 0x140000000L, 2, false, false, true, -1, 2, BothNative),
            (OpCodes.And, 0x1ffffffffL, 0x180000000L, false, false, true, -1, 1, BothNative),
            (OpCodes.Shl, 1, 32, false, true, false, 1, 0, BothNative),
            (OpCodes.Shr, 0x180000000L, 32, false, true, false, int.MinValue, 1, BothNative),
            (OpCodes.Shr_Un, 0x180000000L, 31, false, true, false, 1, 3, BothNative),
            (OpCodes.Neg, 0x180000001L, 0, true, false, true, 0, -2, BothNative),
            (OpCodes.Cgt_Un, -1, 0x100000001L, false, false, false, 1, 1, BothNative),
            (OpCodes.Clt, -2147483649L, 0, false, false, false, 0, 1, BothNative),
            (OpCodes.Add, -1, 0x100000001L, false, false, true, 0, 1, LeftI32),
            (OpCodes.Sub, 0x100000000L, -1, false, false, true, 0, 1, RightI32),
            (OpCodes.And, 0x100000001L, -1, false, false, true, 0, 1, RightI32),
            (OpCodes.Cgt_Un, -1, 0x100000001L, false, false, false, 1, 1, LeftI32),
            (OpCodes.Ceq, 0xffffffffL, -1, false, false, false, 1, 0, RightI32),
            (OpCodes.Shl, 1, 32, false, true, false, 1, 0, NativeShiftCount),
        ];
        foreach (var c in cases)
        {
            var raw = new List<byte>();
            var oracle = new DynamicMethod("NativeArithmetic", typeof(int), Type.EmptyTypes);
            var il = oracle.GetILGenerator();
            void Emit(OpCode opcode)
            {
                if (opcode.Size == 2) raw.Add((byte)(unchecked((ushort)opcode.Value) >> 8));
                raw.Add(unchecked((byte)opcode.Value));
                il.Emit(opcode);
            }
            void Native(long value)
            {
                raw.Add(0x21);
                for (int i = 0; i < 8; i++) raw.Add(unchecked((byte)(value >> (i * 8))));
                il.Emit(OpCodes.Ldc_I8, value);
                Emit(OpCodes.Conv_I);
            }
            void Count(byte n)
            {
                raw.AddRange([0x1f, n]);
                il.Emit(OpCodes.Ldc_I4_S, (sbyte)n);
            }
            void Int32(int value)
            {
                raw.Add(0x20);
                for (int i = 0; i < 4; i++) raw.Add(unchecked((byte)(value >> (i * 8))));
                il.Emit(OpCodes.Ldc_I4, value);
            }
            if (c.Form == LeftI32) Int32((int)c.Left); else Native(c.Left);
            if (c.Shift && c.Form != NativeShiftCount) Count((byte)c.Right);
            else if (c.Form == RightI32) Int32((int)c.Right);
            else if (!c.Unary) Native(c.Right);
            Emit(c.Op);
            if (c.High)
            {
                Emit(OpCodes.Conv_I8);
                Count(32);
                Emit(OpCodes.Shr_Un);
            }
            Emit(OpCodes.Conv_I4);
            Emit(OpCodes.Ret);
            int native = oracle.CreateDelegate<Func<int>>()();
            if (native != (IntPtr.Size == 4 ? c.Narrow : c.Wide))
                throw new Exception($"Native arithmetic formula disagreed with .NET: {c.Op}, {native}");
            yield return (EntryImages.Build(0, false, maxStack: 2, instructions: raw.ToArray()), c.Narrow, c.Wide);
        }
    }

    private static IEnumerable<(byte[] Image, int Narrow, int Wide)> NativeCases() =>
        NativeConversions().Concat(NativeArithmetic());

    private static IEnumerable<(byte[] Image, int Narrow, uint WideFault)> NativeArrays()
    {
        foreach (var (entry, narrow, fault) in new (Func<int>, int, uint)[]
        {
            (ArrayPrograms.NativeRead, 57, WasmArrays.Bounds),
            (ArrayPrograms.NativeWrite, 65, WasmArrays.Bounds),
            (ArrayPrograms.NativeAllocate, 73, WasmArrays.Overflow)
        })
        {
            try
            {
                if (entry() != narrow || IntPtr.Size != 4)
                    throw new Exception("Incorrect .NET native array oracle result");
            }
            catch (IndexOutOfRangeException) when (IntPtr.Size == 8 && fault == WasmArrays.Bounds) { }
            catch (OverflowException) when (IntPtr.Size == 8 && fault == WasmArrays.Overflow) { }
            // Roslyn inserts conv.i8; conv.ovf.i after loading the nint
            // local. That round trip is an identity at either width. Remove
            // it in the fixture to exercise the IL native operand itself.
            var image = Entry(entry);
            var il = entry.Method.GetMethodBody()!.GetILAsByteArray()!;
            int at = image.AsSpan().IndexOf(il);
            byte[] pattern = [fault == WasmArrays.Overflow ? (byte)0xd3 : (byte)0x06, 0x6a, 0xd4];
            int conversion = il.AsSpan().IndexOf(pattern);
            if (at < 0 || at != image.AsSpan().LastIndexOf(il) || conversion < 0 ||
                conversion != il.AsSpan().LastIndexOf(pattern))
                throw new Exception($"Unexpected {entry.Method.Name} IL fixture: {Convert.ToHexString(il)}");
            image.AsSpan(at + conversion + 1, 2).Clear(); // nop; nop
            yield return (image, narrow, fault);
        }
    }

    private static byte[] LeaveWithArray(bool retain = false)
    {
        byte[] allocate = [0x1f, 100, 0x8d, 2, 0, 0, 1];
        byte[] code = retain
            ? [..allocate, 0x25, 0x0a, 0x25, 0x16, 0x1f, 17, 0x9e, 0xde, 0,
                ..allocate, 0x25, 0x16, 0x1f, 42, 0x9e, 0x26, 0x06, 0x16, 0x94, 0x2a]
            : [..allocate, 0xde, 0, ..allocate, 0x8e, 0x69, 0x2a];
        var image = EntryImages.Build(0, false, maxStack: retain ? 4 : 1, locals: retain ? 1 : 0,
            intArrayFixture: true, instructions: code);
        var context = new System.Runtime.Loader.AssemblyLoadContext(null, isCollectible: true);
        try
        {
            using var bytes = new MemoryStream(image, writable: false);
            if (context.LoadFromStream(bytes).EntryPoint?.Invoke(null, null) is not int value || value != (retain ? 17 : 100))
                throw new Exception("Incorrect .NET result for leaving an array on the stack");
        }
        finally { context.Unload(); }
        return image;
    }

    private static IEnumerable<(byte[] Image, int Expected)> FinallyDestinations()
    {
        foreach (int destinations in new[] { 1, 2, 3 })
        foreach (int choice in Enumerable.Range(0, Math.Max(destinations, 2)))
        {
            var image = EntryImages.Build(0, false, maxStack: 2, locals: 1, exceptionPadding: 0,
                finallyChoice: choice, splitFinallyContinuation: destinations >= 2, thirdFinallyContinuation: destinations == 3);
            int expected = choice == 0 ? 25 : choice == 2 ? 245 : destinations >= 2 ? 135 : 35;
            var context = new System.Runtime.Loader.AssemblyLoadContext(null, isCollectible: true);
            try
            {
                using var bytes = new MemoryStream(image, writable: false);
                if (context.LoadFromStream(bytes).EntryPoint?.Invoke(null, null) is not int value || value != expected)
                    throw new Exception("Incorrect .NET multi-leave fixture");
            }
            finally { context.Unload(); }
            yield return (image, expected);
        }
    }

    private static IEnumerable<(byte[] Image, int Expected)> TwoFinallyCases()
    {
        foreach (var (program, expected) in new (Func<int>, int)[]
        {
            (ExceptionPrograms.NestedFinallyOnLeave, 123),
            (ExceptionPrograms.NestedThenOuterLeave, 1243),
            (ExceptionPrograms.NestedFinallyWithTwoDestinations, 1366),
            (ExceptionPrograms.NestedFinallyWithTwoDynamicHandlers, 2489),
            (ExceptionPrograms.SeparateFinallyHandlers, 250)
        })
        {
            if (program() != expected) throw new Exception($"Incorrect .NET nested finally oracle for {program.Method.Name}");
            yield return (Entry(program), expected);
        }
    }

    private static IEnumerable<(byte[] Image, int Expected)> FinallyCases()
    {
        foreach (var test in FinallyDestinations().Concat(TwoFinallyCases())) yield return test;
        yield return (Entry(ExceptionPrograms.FinallyWithOutsideArrays), ExceptionPrograms.FinallyWithOutsideArrays());
        yield return (Entry(ExceptionPrograms.FinallyWithMixedCalls), ExceptionPrograms.FinallyWithMixedCalls());
        yield return (Entry(ExceptionPrograms.FinallyCallsFloatDivision), ExceptionPrograms.FinallyCallsFloatDivision());
    }

    private static byte[] ClosedPrimitiveInstances(bool wideHeaps = false)
    {
        // The repeated Int32 instantiation should reuse a single callee;
        // Int64 gets a separate callee despite having the same IL definition.
        byte[] image = EntryImages.Build(0, wideHeaps, maxStack: 2, genericMetadata: true,
            unconstrainedGeneric: true, genericCallsHelper: true, callees: [new(0, [0x1f, 123, 0x2a])],
            instructions: [0x28, 1, 0, 0, 0x2b, 0x28, 3, 0, 0, 0x2b, 0x58, 0x28, 1, 0, 0, 0x2b, 0x58, 0x2a]);
        var context = new System.Runtime.Loader.AssemblyLoadContext(null, isCollectible: true);
        try
        {
            using var stream = new MemoryStream(image, writable: false);
            if (context.LoadFromStream(stream).EntryPoint?.Invoke(null, null) is not 369)
                throw new Exception("Incorrect CLR primitive MethodSpec oracle");
        }
        finally { context.Unload(); }
        var result = PeBatch.Pack([image], PeHeaderChecks.GraphBudget, new WasmTarget().Bind()).ExecuteScalar();
        if (result.Graph[^1] != 4 || result.Graph[MethodQueue.DecodedTemplateIndex(PeHeaderChecks.GraphBudget)] != 3)
            throw new Exception("Four closed instances must come from exactly three decoded definitions");
        int end = result.Graph.Length - 1;
        int i4 = end - MethodDirectory.Fields * 2, i8 = end - MethodDirectory.Fields * 3;
        if (result.Graph[i4] != result.Graph[i8] ||
            result.Graph[i4 + 1] != 8u << 16 || result.Graph[i8 + 1] != (10u << 16 | TemplateQueueLayout.ReusedTemplate))
            throw new Exception("The closed directory conflated a definition with its substitutions or imported the template twice");
        foreach (int instance in new[] { i4, i8 })
        {
            int firstInstruction = (int)result.Graph[instance + 2] * SsaRows.Stride;
            if (result.Graph[firstInstruction] != ResidentOps.Call || result.Graph[firstInstruction + SsaRows.High] != 4)
                throw new Exception("A shared template lost its frozen call binding");
        }
        var linkedBatch = PeBatch.LinkBatch([[image]], new WasmTarget().Bind());
        var linked = linkedBatch.ExecuteScalar();
        int linkedCapacity = PeBatch.Image(linkedBatch.Bytes.Span, 0).Length;
        if (linked.Publication[0] != 0 ||
            linked.Graph[MethodQueue.DecodedTemplateIndex(linkedCapacity)] != 3 ||
            !linked.Artifact(0).SequenceEqual(result.Artifact(0)))
            throw new Exception("Linked import changed local closed-instance identity");
        return image;
    }

    private static byte[] SubstitutedGenericCalls(bool mismatch = false, bool locals = false)
    {
        // The same identity body carries an I4 and an I8 through real calls.
        // The conversion happens after the I8 result returns to the caller.
        byte[] image = EntryImages.Build(0, false, maxStack: 2, genericMetadata: true,
            unconstrainedGeneric: true, genericIdentity: true, genericLocal: locals,
            instructions: mismatch
                ? [0x1f, 25, 0x28, 3, 0, 0, 0x2b, 0x69, 0x2a]
                : [0x1f, 17, 0x28, 1, 0, 0, 0x2b, 0x21, 25, 0, 0, 0, 0, 0, 0, 0,
                    0x28, 3, 0, 0, 0x2b, 0x69, 0x58, 0x2a]);
        if (mismatch) return image;
        var context = new System.Runtime.Loader.AssemblyLoadContext(null, isCollectible: true);
        try
        {
            using var stream = new MemoryStream(image, writable: false);
            if (context.LoadFromStream(stream).EntryPoint?.Invoke(null, null) is not 42)
                throw new Exception("Incorrect CLR substituted-argument oracle");
        }
        finally { context.Unload(); }
        return image;
    }

    private static (PeBatch Batch, Case[] Cases) Compile()
    {
        var images = new List<byte[]> { File.ReadAllBytes(typeof(Fixture).Assembly.Location) };
        var results = new List<(int Value, uint Status)> { (Fixture.Main(), 0) };
        images.Add(File.ReadAllBytes(typeof(Radix).Assembly.Location));
        results.Add((Radix.Main(), 0));
        foreach (bool wideHeaps in new[] { false, true })
        {
            images.Add(ClosedPrimitiveInstances(wideHeaps));
            results.Add((369, 0));
        }
        images.Add(SubstitutedGenericCalls());
        results.Add((42, 0));
        images.Add(Entry(GenericPrograms.EchoTwoWidths));
        results.Add((GenericPrograms.EchoTwoWidths(), 0));
        images.Add(Entry(GenericPrograms.Combined));
        results.Add((GenericPrograms.Combined(), 0));
        images.Add(Entry(GenericPrograms.ConstrainedCall));
        results.Add((GenericPrograms.ConstrainedCall(), SsaRows.Unsupported));
        images.Add(Entry(GenericPrograms.SymbolicFlow));
        results.Add((GenericPrograms.SymbolicFlow(), 0));
        var forwarded = Entry(GenericPrograms.ForwardedFlow);
        var closure = PeBatch.Pack([forwarded], PeHeaderChecks.GraphBudget).ExecuteScalar();
        if (closure.Graph[^1] != 6 || closure.Graph[MethodQueue.DecodedTemplateIndex(PeHeaderChecks.GraphBudget)] != 4)
            throw new Exception("Forwarded recursive instances did not close by definition and substitution");
        images.Add(forwarded);
        results.Add((GenericPrograms.ForwardedFlow(), 0));
        images.Add(Entry(GenericPrograms.ForwardedLater));
        results.Add((GenericPrograms.ForwardedLater(), 0));
        images.Add(EntryImages.Build(0, false, maxStack: 2, genericMetadata: true,
            unconstrainedGeneric: true, genericIdentity: true, genericArithmetic: true,
            instructions: [0x1f, 21, 0x28, 1, 0, 0, 0x2b, 0x2a]));
        results.Add((0, SsaRows.Unsupported));
        images.Add(SubstitutedGenericCalls(locals: true));
        results.Add((42, 0));
        images.Add(SubstitutedGenericCalls(mismatch: true));
        results.Add((0, IntegerGraph.Invalid));
        foreach (var test in FloatComparisons().Concat(FloatLocalCases()).Concat(FloatCallCases()))
        {
            images.Add(test.Image);
            results.Add((test.Expected, 0));
        }
        var faults = new Dictionary<int, int>();
        foreach (var test in FaultableIntegerCases().Concat(MixedNativeFaults(false)).Concat(CheckedConversionCases(wideTarget: false)).Concat(CheckedFloatConversions(false)))
        {
            faults[images.Count] = test.Fault;
            images.Add(test.Image);
            results.Add((test.Expected, 0));
        }
        foreach (Func<int> program in new Func<int>[] { ArrayPrograms.Alias, ArrayPrograms.Recursive, ArrayPrograms.LoopAllocation,
            ArrayPrograms.Escape, ArrayPrograms.Returned, ArrayPrograms.ReturnedAlias, ArrayPrograms.ReturnedNull,
            ArrayPrograms.SwitchBorrow, ArrayPrograms.WideBorrow,
            ArrayPrograms.Transfer, ArrayPrograms.CallerAlias, ArrayPrograms.LastUse, ArrayPrograms.RecursiveTransfer,
            ArrayPrograms.Direct, ArrayPrograms.Wrapped, ArrayPrograms.Gaps, ArrayPrograms.StackRoots, ArrayPrograms.LoopAlias,
            ArrayPrograms.Empty, ArrayPrograms.Singleton, ArrayPrograms.Large, ArrayPrograms.Below,
            ArrayPrograms.Above, ArrayPrograms.Missing, ArrayPrograms.EmptyWrite, ArrayPrograms.Negative })
        {
            int value = 0;
            try { value = program(); }
            catch (IndexOutOfRangeException) { faults[images.Count] = WasmArrays.Bounds; }
            catch (NullReferenceException) { faults[images.Count] = WasmArrays.Null; }
            catch (OverflowException) { faults[images.Count] = WasmArrays.Overflow; }
            images.Add(Entry(program));
            results.Add((value, 0));
        }
        try { ExceptionPrograms.ArrayThenDivide(); throw new Exception("Expected .NET divide-by-zero fault"); }
        catch (DivideByZeroException) { }
        faults[images.Count] = WasmArrays.DivideByZero;
        images.Add(Entry(ExceptionPrograms.ArrayThenDivide));
        results.Add((0, 0));
        images.Add(Entry(ExceptionPrograms.FinallyCallsDivision));
        results.Add((0, IntegerSignatures.Unsupported));
        images.Add(Entry(ExceptionPrograms.FinallyCallsFloatDivision));
        results.Add((ExceptionPrograms.FinallyCallsFloatDivision(), 0));
        faults[images.Count] = WasmArrays.Exhausted;
        images.Add(Entry(ArrayPrograms.Exhaust));
        results.Add((0, 0));
        images.Add(LeaveWithArray());
        results.Add((100, 0));
        images.Add(LeaveWithArray(retain: true));
        results.Add((17, 0));
        images.Add(Entry(ArrayPrograms.OtherType));
        results.Add((0, SsaRows.Unsupported));
        int library = images.Count;
        images.Add(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Library.dll")));
        results.Add((0, 0));
        foreach (var source in new[] { images[0], images[library] })
        {
            var duplicate = source.ToArray();
            int offset = duplicate.AsSpan().IndexOf("wide_64"u8);
            "bits_λ"u8.CopyTo(duplicate.AsSpan(offset));
            images.Add(duplicate);
            results.Add((0, ExportRoots.Invalid));
            foreach (byte[] malformed in new byte[][] { [0xff], [0xc0, 0x80], [0xed, 0xa0, 0x80], [0xf4, 0x90, 0x80, 0x80] })
            {
                var invalid = source.ToArray();
                malformed.CopyTo(invalid, offset);
                images.Add(invalid);
                results.Add((0, ExportRoots.Invalid));
            }
            var truncated = source.ToArray();
            truncated[offset - 1] = 63;
            images.Add(truncated);
            results.Add((0, ExportRoots.Invalid));
        }
        foreach (var sample in IntegerGraphChecks.Valid())
        {
            images.Add(EntryImages.Build(0, false, maxStack: 8, instructions: sample.Il,
                locals: sample.Locals, callees: sample.Callees, genericMetadata: sample.GenericFixture));
            results.Add((sample.Result, 0));
        }
        foreach (var (input, narrow, _) in NativeCases())
        {
            images.Add(input);
            results.Add((narrow, 0));
        }
        foreach (var (input, narrow, _) in NativeArrays())
        {
            images.Add(input);
            results.Add((narrow, 0));
        }
        if (ExceptionPrograms.SimpleFinallyOnLeave() != 25)
            throw new Exception("Incorrect .NET normal finally oracle");
        images.Add(Entry(ExceptionPrograms.SimpleFinallyOnLeave));
        results.Add((25, 0));
        images.Add(Entry(ExceptionPrograms.FinallyViaCall));
        results.Add((ExceptionPrograms.FinallyViaCall(), 0));
        foreach (var (program, expected, status) in new (Func<int>, int, uint)[]
        {
            (ExceptionPrograms.FinallyWithPureCall, 35, 0),
            (ExceptionPrograms.FinallyWithUnrelatedArray, 42, 0),
            (ExceptionPrograms.FinallyWithPostCleanupCall, 39, 0),
            (ExceptionPrograms.FinallyWithOutsideArrays, 39, 0),
            (ExceptionPrograms.FinallyWithProtectedArray, 35, IntegerSignatures.Unsupported),
            (ExceptionPrograms.FinallyCallsCalleeWithOutsideArrays, 40, IntegerSignatures.Unsupported),
            (ExceptionPrograms.SeparateFinallyWithProtectedCall, 260, IntegerSignatures.Unsupported),
            (ExceptionPrograms.FinallyWithMixedCalls, 39, 0),
            (ExceptionPrograms.FinallyWithEffectfulCall, 45, IntegerSignatures.Unsupported)
        })
        {
            if (program() != expected) throw new Exception("Incorrect .NET effect oracle");
            images.Add(Entry(program));
            results.Add((expected, status));
        }
        foreach (var (image, expected) in FinallyDestinations().Concat(TwoFinallyCases()))
        {
            images.Add(image);
            results.Add((expected, 0));
        }

        // First exercise the same fixtures under the CLR. The resident subset
        // must not publish an artifact until its exception edges can preserve them.
        foreach (var (program, expected) in new (Func<int>, int)[]
        {
            (ExceptionPrograms.FilterBeforeFinally, 42),
            (ExceptionPrograms.FilterFailureContinuesSearch, 42),
            (ExceptionPrograms.ThreeNestedFinally, 1234)
        })
        {
            if (program() != expected) throw new Exception($"Incorrect .NET exception oracle for {program.Method.Name}");
            images.Add(Entry(program));
            results.Add((expected, IntegerSignatures.Unsupported));
        }
        images.Add(EntryImages.Build(42, false, ownerInitializer: true));
        results.Add((0, 11));
        foreach (var (il, status) in IntegerGraphChecks.InvalidCases())
        {
            images.Add(EntryImages.Build(0, false, instructions: il));
            results.Add((0, status));
        }
        var batch = PeBatch.Pack(images.ToArray(), PeHeaderChecks.GraphBudget, new WasmTarget().Bind());
        var output = batch.ExecuteScalar();
        var cases = results.Select((test, lane) =>
        {
            if (output.Publication[2 * lane] != test.Status ||
                (output.Publication[2 * lane + 1] == 0) != (test.Status != 0))
                throw new Exception($"Unexpected module publication for lane {lane}: {output.Publication[2 * lane]}");
            byte[] bytes = [];
            ResidentDiagnostic? diagnostic = null;
            try { bytes = output.Artifact(lane); }
            catch (ResidentCompilationException rejected) when (test.Status != 0) { diagnostic = rejected.Diagnostic; }
            if ((diagnostic is null) != (test.Status == 0) || diagnostic == ResidentDiagnostics.Unknown)
                throw new Exception($"Missing stable diagnostic for status {test.Status}");
            return new Case(test.Value, test.Status, bytes, faults.GetValueOrDefault(lane), lane == library, diagnostic);
        }).ToArray();
        if (output.Diagnostics[0] != cases.Count(c => c.Status != 0))
            throw new Exception("Compilation failures missing from diagnostics");
        return (batch, cases);
    }

    private static readonly int[][] Bits = (from x in new[] { int.MinValue, -65537, -32768, -129, -1, 0, 1, 127, 255, 65535, int.MaxValue }
        from count in new[] { -65, -1, 0, 1, 7, 15, 31, 32, 33, 63, 64, 65 }
        select new[] { x, count, Fixture.Bits(x, count) }).ToArray();
    private static readonly string[][] Wide = (from x in new[] { long.MinValue, -4294967297L, -1, 0, 1, 4294967297L, long.MaxValue }
        from count in new[] { 0, 1, 3 }
        select new[] { x.ToString(), count.ToString(), Fixture.Accumulate(count, x).ToString() }).ToArray();

    private static (PeBatch Batch, byte[] Module, ResidentDiagnostic?[] Diagnostics) Link()
    {
        var root = Entry(ArrayPrograms.Linked);
        var bridge = File.ReadAllBytes(typeof(Samples.Numeric).Assembly.Location);
        var leaf = File.ReadAllBytes(typeof(Fixture).Assembly.Location);
        var batch = PeBatch.Link(root, [bridge, leaf], new WasmTarget().Bind());
        var imported = batch.ExecuteScalar();
        var module = imported.Artifact(0);
        int tail = imported.Graph.Length - 1;
        var closed = Enumerable.Range(1, (int)imported.Graph[tail])
            .Select(i => tail - i * MethodDirectory.Fields)
            .Select(slot => (Definition: imported.Graph[slot],
                Substitution: imported.Graph[slot + 1] & SsaRows.CallSubstitutionMask))
            .Where(key => key.Substitution != 0).ToArray();
        if (closed.Length != 2 || closed[0].Definition != closed[1].Definition ||
            closed[0].Substitution != 8u << 16 || closed[1].Substitution != 10u << 16)
            throw new Exception("Linked calls did not bind to one definition with two distinct substitutions");
        if (!module.SequenceEqual(ResidentCompiler.CompileWasm(root, [leaf, bridge], new())))
            throw new Exception("Reference order affected linked artifact");
        var wrongVersion = leaf.ToArray();
        using (var pe = new PEReader(new MemoryStream(wrongVersion)))
        {
            int identity = pe.PEHeaders.MetadataStartOffset + pe.GetMetadataReader().GetTableMetadataOffset(TableIndex.Assembly);
            wrongVersion[identity + 4] ^= 1;
        }
        if (!module.SequenceEqual(ResidentCompiler.CompileWasm(root, [wrongVersion, leaf, bridge], new())))
            throw new Exception("Unrelated version changed binding");
        foreach (byte[][] refs in new byte[][][] { [bridge], [leaf], [bridge, bridge, leaf], [bridge, wrongVersion], [bridge, leaf[..128]] })
        {
            var result = PeBatch.Link(root, refs, new WasmTarget().Bind()).ExecuteScalar();
            if (result.Publication is not [MemberBinding.Unresolved, 0])
                throw new Exception($"Unexpected binding failure {result.Publication[0]}");
        }
        var cyclicScope = root.ToArray();
        using (var pe = new PEReader(new MemoryStream(cyclicScope)))
        {
            var md = pe.GetMetadataReader();
            var nested = md.TypeReferences.Single(handle =>
            {
                var type = md.GetTypeReference(handle);
                if (md.GetString(type.Name) != "Numeric" || type.ResolutionScope.Kind != HandleKind.TypeReference)
                    return false;
                var middle = md.GetTypeReference((TypeReferenceHandle)type.ResolutionScope);
                return middle.ResolutionScope.Kind == HandleKind.TypeReference &&
                    md.GetString(md.GetTypeReference((TypeReferenceHandle)middle.ResolutionScope).Name) == "Left";
            });
            // The small fixture uses a two-byte ResolutionScope index. Make the
            // nested reference name itself rather than its enclosing type.
            int rid = MetadataTokens.GetRowNumber(nested), size = md.GetTableRowSize(TableIndex.TypeRef);
            if (size != 6) throw new Exception("Unexpected TypeRef width for the nested fixture");
            int at = pe.PEHeaders.MetadataStartOffset + md.GetTableMetadataOffset(TableIndex.TypeRef) + (rid - 1) * size;
            BinaryPrimitives.WriteUInt16LittleEndian(cyclicScope.AsSpan(at), checked((ushort)((rid << 2) | 3)));
        }
        var lanes = PeBatch.LinkBatch([[root, bridge, leaf], [root, bridge, wrongVersion], [root, leaf, bridge],
            [cyclicScope, bridge, leaf], [Entry(ArrayPrograms.LinkedConstraint), bridge, leaf],
            [root, wrongVersion, bridge]], new WasmTarget().Bind());
        var results = lanes.ExecuteScalar();
        if (!results.Artifact(0).SequenceEqual(module) || !results.Artifact(2).SequenceEqual(module) ||
            results.Publication[2] != MemberBinding.Unresolved || results.Publication[3] != 0 ||
            results.Publication[6] != MemberBinding.Unresolved || results.Publication[7] != 0 ||
            results.Publication[8] != SsaRows.Unsupported || results.Publication[9] != 0)
            throw new Exception("Cross-lane binding error");
        var normalIds = VerifyLinkedMethodIds(results, 0, [root, bridge, leaf]);
        var reversedIds = VerifyLinkedMethodIds(results, 2, [root, leaf, bridge]);
        if (!normalIds.SequenceEqual(reversedIds))
            throw new Exception("Input reference order changed the frozen semantic identities");
        var origins = Enumerable.Range(0, lanes.Count).Select(results.Diagnostic).ToArray();
        uint compute = (uint)typeof(Samples.Numeric).GetMethod(nameof(Samples.Numeric.Compute), [typeof(int), typeof(int)])!.MetadataToken;
        uint constrained = (uint)typeof(Samples.Numeric).GetMethod(nameof(Samples.Numeric.NeedsStruct))!.MetadataToken;
        string bridgeName = typeof(Samples.Numeric).Assembly.GetName().Name!;
        var rootMethod = ((Func<int>)ArrayPrograms.Linked).Method;
        if (origins[0] is not null || origins[2] is not null ||
            origins[1]?.Origin != new ResidentDiagnosticOrigin(1, compute, bridgeName, nameof(Samples.Numeric.Compute)) ||
            origins[3]?.Origin != new ResidentDiagnosticOrigin(0, (uint)rootMethod.MetadataToken,
                rootMethod.DeclaringType!.Assembly.GetName().Name, rootMethod.Name) ||
            origins[4]?.Origin != new ResidentDiagnosticOrigin(1, constrained, bridgeName, nameof(Samples.Numeric.NeedsStruct)) ||
            origins[5]?.Origin != new ResidentDiagnosticOrigin(2, compute, bridgeName, nameof(Samples.Numeric.Compute)))
            throw new Exception("Wrong diagnostic origin for root or linked method: " + JsonSerializer.Serialize(origins));
        return (lanes, module, origins);
    }

    private static IEnumerable<(byte[] Image, int Expected)> WideProgramCases() =>
        FinallyCases().Concat(FloatComparisons()).Concat(FloatLocalCases()).Concat(FloatCallCases()).Append((ClosedPrimitiveInstances(), 369)).Append((SubstitutedGenericCalls(), 42))
            .Append((Entry(GenericPrograms.EchoTwoWidths), GenericPrograms.EchoTwoWidths()))
            .Append((Entry(GenericPrograms.Combined), GenericPrograms.Combined()))
            .Append((Entry(GenericPrograms.SymbolicFlow), GenericPrograms.SymbolicFlow()))
            .Append((SubstitutedGenericCalls(locals: true), 42))
            .Append((Entry(GenericPrograms.ForwardedFlow), GenericPrograms.ForwardedFlow()))
            .Append((Entry(GenericPrograms.ForwardedLater), GenericPrograms.ForwardedLater()));

    private static IEnumerable<(byte[] Image, int Expected)> FloatComparisons()
    {
        static (byte[] Image, int Expected) Build(Action<List<byte>, ILGenerator> body)
        {
            var oracle = new DynamicMethod("FloatComparison", typeof(int), Type.EmptyTypes);
            var bytes = new List<byte>();
            ILGenerator il = oracle.GetILGenerator();
            body(bytes, il);
            return (EntryImages.Build(0, false, maxStack: 2, instructions: bytes.ToArray()),
                oracle.CreateDelegate<Func<int>>()());
        }
        static void Op(List<byte> bytes, ILGenerator il, OpCode code)
        {
            if (code.Size == 2) bytes.Add(0xfe);
            bytes.Add(unchecked((byte)code.Value));
            il.Emit(code);
        }
        static void Literal(List<byte> bytes, ILGenerator il, double value, bool r4)
        {
            if (r4) il.Emit(OpCodes.Ldc_R4, (float)value);
            else il.Emit(OpCodes.Ldc_R8, value);
            long bits = r4 ? BitConverter.SingleToInt32Bits((float)value) : BitConverter.DoubleToInt64Bits(value);
            bytes.Add(r4 ? (byte)0x22 : (byte)0x23);
            for (int i = 0; i < (r4 ? 4 : 8); i++) bytes.Add(unchecked((byte)(bits >> (i * 8))));
        }

        foreach (var (opcode, a, b, single) in new (OpCode, double, double, bool)[]
        {
            (OpCodes.Ceq, +0.0, -0.0, false), (OpCodes.Ceq, double.NaN, double.NaN, true),
            (OpCodes.Cgt, double.NaN, 1, false), (OpCodes.Cgt_Un, 1, double.NaN, false),
            (OpCodes.Clt, double.Epsilon, 0, false), (OpCodes.Clt_Un, double.NaN, 1, true),
            (OpCodes.Clt_Un, 2, 1, false), (OpCodes.Cgt_Un, float.Epsilon, 0, true),
            (OpCodes.Clt, float.NegativeInfinity, float.PositiveInfinity, true)
        })
            yield return Build((bytes, il) =>
            {
                Literal(bytes, il, a, single); Literal(bytes, il, b, single);
                Op(bytes, il, opcode); Op(bytes, il, OpCodes.Ret);
            });

        foreach (var opcode in new[] { OpCodes.Beq_S, OpCodes.Bne_Un_S,
            OpCodes.Bgt_S, OpCodes.Bge_S, OpCodes.Blt_S, OpCodes.Ble_S,
            OpCodes.Bgt_Un_S, OpCodes.Bge_Un_S, OpCodes.Blt_Un_S, OpCodes.Ble_Un_S })
        foreach (double a in new[] { double.NaN, 1.0, 2.0 })
            yield return Build((bytes, il) =>
            {
                Literal(bytes, il, a, false); Literal(bytes, il, 1, false);
                Label taken = il.DefineLabel();
                il.Emit(opcode, taken);
                bytes.AddRange([unchecked((byte)opcode.Value), 2]);
                Op(bytes, il, OpCodes.Ldc_I4_0); Op(bytes, il, OpCodes.Ret);
                il.MarkLabel(taken);
                Op(bytes, il, OpCodes.Ldc_I4_1); Op(bytes, il, OpCodes.Ret);
            });

        foreach (var (opcode, value, wide, expected) in new (OpCode, long, bool, double)[]
        {
            (OpCodes.Conv_R4, 16777217, false, 16777216), (OpCodes.Conv_R8, 16777217, false, 16777217),
            (OpCodes.Conv_R_Un, -1, false, uint.MaxValue), (OpCodes.Conv_R8, -1, false, -1),
            (OpCodes.Conv_R_Un, -1, true, (double)ulong.MaxValue),
            (OpCodes.Conv_R8, long.MinValue, true, long.MinValue),
            (OpCodes.Conv_R4, (1L << 62) + (1L << 38) + 1, true, (float)((1L << 62) + (1L << 38) + 1))
        })
            yield return Build((bytes, il) =>
            {
                bytes.Add(wide ? (byte)0x21 : (byte)0x20);
                for (int i = 0; i < (wide ? 8 : 4); i++) bytes.Add(unchecked((byte)(value >> (i * 8))));
                if (wide) il.Emit(OpCodes.Ldc_I8, value); else il.Emit(OpCodes.Ldc_I4, (int)value);
                Op(bytes, il, opcode);
                Literal(bytes, il, expected, opcode == OpCodes.Conv_R4);
                Op(bytes, il, OpCodes.Ceq); Op(bytes, il, OpCodes.Ret);
            });

        foreach (var (op, left, right, leftSingle, rightSingle, expected) in
            new (OpCode, double, double, bool, bool, double)[]
        {
            (OpCodes.Add, 16777216, 1, true, true, 16777216),
            (OpCodes.Add, 16777216, 1, true, false, 16777217),
            (OpCodes.Add, 16777216, 1, false, true, 16777217),
            (OpCodes.Add, 9007199254740992, 1, false, false, 9007199254740992),
            (OpCodes.Sub, 16777216, -1, true, true, 16777216),
            (OpCodes.Sub, 16777216, -1, false, true, 16777217),
            (OpCodes.Sub, 1, 3, true, false, -2),
            (OpCodes.Mul, 4097, 4097, true, true, 16785408),
            (OpCodes.Mul, 4097, 4097, true, false, 16785409),
            (OpCodes.Mul, float.Epsilon, 0.5, true, true, 0),
            (OpCodes.Mul, float.Epsilon, 0.5, true, false, (double)float.Epsilon / 2),
            (OpCodes.Mul, float.MaxValue, 2, true, true, double.PositiveInfinity),
            (OpCodes.Mul, double.MaxValue, 2, false, false, double.PositiveInfinity),
            (OpCodes.Mul, 0, double.PositiveInfinity, false, false, double.NaN),
            (OpCodes.Div, 1, 3, true, true, (double)(1f / 3f)),
            (OpCodes.Div, 1, 3, true, false, 1.0 / 3),
            (OpCodes.Div, -1, 3, false, true, -1.0 / 3),
            (OpCodes.Div, 1, 0.0, true, true, double.PositiveInfinity),
            (OpCodes.Div, 1, -0.0, true, true, double.NegativeInfinity),
            (OpCodes.Div, 1, -0.0, false, false, double.NegativeInfinity),
            (OpCodes.Div, 0, 0, false, false, double.NaN),
            (OpCodes.Div, double.PositiveInfinity, double.PositiveInfinity, false, false, double.NaN),
            (OpCodes.Div, float.Epsilon, 2, true, true, 0),
            (OpCodes.Div, float.Epsilon, 2, true, false, (double)float.Epsilon / 2),
        })
            yield return Build((bytes, il) =>
            {
                Literal(bytes, il, left, leftSingle);
                Literal(bytes, il, right, rightSingle);
                Op(bytes, il, op);
                Literal(bytes, il, expected, false);
                Op(bytes, il, double.IsNaN(expected) ? OpCodes.Clt_Un : OpCodes.Ceq);
                Op(bytes, il, OpCodes.Ret);
            });

        // An intermediate must retain single precision through dup and
        // negation, not only directly after ldc.r4 or conv.r4.
        yield return Build((bytes, il) =>
        {
            Literal(bytes, il, -8388608, true);
            Op(bytes, il, OpCodes.Dup); Op(bytes, il, OpCodes.Add); Op(bytes, il, OpCodes.Neg);
            Literal(bytes, il, 1, true);
            Op(bytes, il, OpCodes.Add);
            Literal(bytes, il, 16777216, false);
            Op(bytes, il, OpCodes.Ceq); Op(bytes, il, OpCodes.Ret);
        });

        yield return Build((bytes, il) =>
        {
            Literal(bytes, il, -16777217, false);
            Op(bytes, il, OpCodes.Neg); Op(bytes, il, OpCodes.Conv_R4);
            Literal(bytes, il, 16777216, true);
            Op(bytes, il, OpCodes.Ceq); Op(bytes, il, OpCodes.Ret);
        });
    }

    private static IEnumerable<(byte[] Image, int Expected)> FloatCallCases()
    {
        foreach (var (program, expected) in new (Func<int>, int)[]
        {
            (FloatPrograms.RoundTrip, 17), (FloatPrograms.Recursive, 40),
            (FloatPrograms.NonFinite, 65), (FloatPrograms.ArgumentUpdates, 97)
        })
        {
            if (program() != expected) throw new Exception("Incorrect managed float-call oracle");
            yield return (Entry(program), expected);
        }
    }

    private static IEnumerable<(byte[] Image, int Expected)> FloatLocalCases()
    {
        foreach (bool single in new[] { true, false })
        foreach (var (value, initialized, wideIndex) in new (double, bool, bool)[]
        {
            (0, false, false), (16777217, true, false), (double.Epsilon, true, false),
            (double.MaxValue, true, true), (-0.0, true, true),
            (BitConverter.Int64BitsToDouble(unchecked((long)0xfff0000000000042)), true, false),
            (BitConverter.Int64BitsToDouble(0x7ff8000000000069), true, true)
        })
        {
            var oracle = new DynamicMethod("FloatLocal", typeof(int), Type.EmptyTypes);
            ILGenerator il = oracle.GetILGenerator();
            int slot = wideIndex ? 4 : 0;
            for (int i = 0; i <= slot; i++) il.DeclareLocal(single ? typeof(float) : typeof(double));
            var bytes = new List<byte>();
            void Literal(double number)
            {
                long bits = BitConverter.DoubleToInt64Bits(number);
                bytes.Add(0x23);
                for (int i = 0; i < 8; i++) bytes.Add(unchecked((byte)(bits >> (8 * i))));
                il.Emit(OpCodes.Ldc_R8, number);
            }
            if (initialized)
            {
                Literal(value);
                if (wideIndex) { il.Emit(OpCodes.Stloc_S, (byte)slot); bytes.AddRange([0x13, (byte)slot]); }
                else { il.Emit(OpCodes.Stloc_0); bytes.Add(0x0a); }
            }
            if (wideIndex) { il.Emit(OpCodes.Ldloc, (short)slot); bytes.AddRange([0xfe, 12, (byte)slot, 0]); }
            else { il.Emit(OpCodes.Ldloc_0); bytes.Add(0x06); }
            double stored = single ? (float)value : value;
            Literal(stored);
            il.Emit(double.IsNaN(stored) ? OpCodes.Clt_Un : OpCodes.Ceq);
            il.Emit(OpCodes.Ret);
            bytes.AddRange([0xfe, double.IsNaN(stored) ? (byte)5 : (byte)1, 0x2a]);
            byte[] image = EntryImages.Build(0, false, maxStack: 2, instructions: bytes.ToArray(),
                locals: slot + 1, floatLocals: single, doubleLocals: !single);
            yield return (image, oracle.CreateDelegate<Func<int>>()());
        }
    }

    private static void CheckCanonicalFloatStore()
    {
        // Functionally the current subset can test unordered values but
        // cannot observe payloads. Check the backend guard and its exact
        // positive quiet-NaN constant independently of the input payload.
        byte[] canonicalBranch = [0x56, 0x04, 0x7e, 0x42, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80,
            0xfc, 0xff, 0, 0x05];
        foreach (var width in new[] { AddressWidth.Bits32, AddressWidth.Bits64 })
        foreach (bool single in new[] { true, false })
        {
            // ldc.r8 negative signaling NaN; stloc; ldc.i4.0; ret.
            byte[] image = EntryImages.Build(0, false, instructions: [0x23, 0x42, 0, 0, 0, 0, 0, 0xf0, 0xff,
                0x0a, 0x16, 0x2a], locals: 1, floatLocals: single, doubleLocals: !single);
            byte[] module = ResidentCompiler.CompileWasm(image, new WasmTarget(Width: width));
            if (module.AsSpan().IndexOf(canonicalBranch) < 0)
                throw new Exception("Float store did not emit the deterministic NaN guard");
        }
    }

    private static IEnumerable<(byte[] Image, int Expected, int Fault)> FaultableIntegerCases()
    {
        foreach (bool wide in new[] { false, true })
        foreach (var (op, code, a, b) in new (OpCode, byte, long, long)[]
        {
            (OpCodes.Div, 0x5b, -19, 4), (OpCodes.Rem, 0x5d, -19, 4),
            (OpCodes.Div_Un, 0x5c, -1, 2), (OpCodes.Rem_Un, 0x5e, -1, 2),
            (OpCodes.Div, 0x5b, 1, 0), (OpCodes.Rem_Un, 0x5e, 1, 0),
            (OpCodes.Div, 0x5b, wide ? long.MinValue : int.MinValue, -1),
            (OpCodes.Rem, 0x5d, wide ? long.MinValue : int.MinValue, -1),
            (OpCodes.Add_Ovf, 0xd6, -13, 7),
            (OpCodes.Add_Ovf, 0xd6, wide ? long.MaxValue : int.MaxValue, 1),
            (OpCodes.Add_Ovf, 0xd6, wide ? long.MinValue : int.MinValue, -1),
            (OpCodes.Add_Ovf_Un, 0xd7, -1, 1),
            (OpCodes.Add_Ovf_Un, 0xd7, wide ? long.MaxValue : int.MaxValue, 1),
            (OpCodes.Sub_Ovf, 0xda, -11, -2),
            (OpCodes.Sub_Ovf, 0xda, wide ? long.MinValue : int.MinValue, 1),
            (OpCodes.Sub_Ovf, 0xda, wide ? long.MaxValue : int.MaxValue, -1),
            (OpCodes.Sub_Ovf_Un, 0xdb, 0, 1),
            (OpCodes.Sub_Ovf_Un, 0xdb, -1, 1),
            (OpCodes.Sub_Ovf_Un, 0xdb, 0, -1),
            (OpCodes.Add_Ovf_Un, 0xd7, 1, -1),
            (OpCodes.Mul_Ovf, 0xd8, 0, wide ? long.MinValue : int.MinValue),
            (OpCodes.Mul_Ovf, 0xd8, -1, wide ? long.MinValue : int.MinValue),
            (OpCodes.Mul_Ovf, 0xd8, wide ? long.MinValue : int.MinValue, -1),
            (OpCodes.Mul_Ovf, 0xd8, wide ? long.MaxValue : int.MaxValue, 2),
            (OpCodes.Mul_Ovf, 0xd8, -9, -7),
            (OpCodes.Mul_Ovf, 0xd8, wide ? long.MinValue : int.MinValue, 1),
            (OpCodes.Mul_Ovf_Un, 0xd9, -1, 1),
            (OpCodes.Mul_Ovf_Un, 0xd9, -1, 2),
            (OpCodes.Mul_Ovf_Un, 0xd9, -1, 0),
            (OpCodes.Mul_Ovf_Un, 0xd9, wide ? long.MaxValue : int.MaxValue, 2)
        })
        {
            var oracle = new DynamicMethod("FaultableInteger", typeof(int), Type.EmptyTypes);
            ILGenerator il = oracle.GetILGenerator();
            var bytes = new List<byte>();
            foreach (long operand in new[] { a, b })
            {
                bytes.Add(wide ? (byte)0x21 : (byte)0x20);
                for (int i = 0; i < (wide ? 8 : 4); i++) bytes.Add(unchecked((byte)(operand >> (8 * i))));
                if (wide) il.Emit(OpCodes.Ldc_I8, operand); else il.Emit(OpCodes.Ldc_I4, (int)operand);
            }
            il.Emit(op); bytes.Add(code);
            if (wide) { il.Emit(OpCodes.Conv_I4); bytes.Add(0x69); }
            il.Emit(OpCodes.Ret); bytes.Add(0x2a);
            int value = 0, fault = 0;
            try { value = oracle.CreateDelegate<Func<int>>()(); }
            catch (DivideByZeroException) { fault = WasmArrays.DivideByZero; }
            catch (OverflowException) { fault = WasmArrays.Overflow; }
            yield return (EntryImages.Build(0, false, maxStack: 2, instructions: bytes.ToArray()), value, fault);
        }
    }

    private static IEnumerable<(byte[] Image, int Expected, int Fault)> MixedNativeFaults(bool wideTarget)
    {
        long max = wideTarget ? long.MaxValue : int.MaxValue;
        long min = wideTarget ? long.MinValue : int.MinValue;
        foreach (var (opcode, native, small, smallFirst) in new (OpCode, long, int, bool)[]
        {
            (OpCodes.Div, min, -1, false), (OpCodes.Div, -5, -19, true),
            (OpCodes.Div_Un, 2, -1, true), (OpCodes.Div_Un, -1, 2, false),
            (OpCodes.Rem, min, -1, false), (OpCodes.Rem_Un, 7, -1, true),
            (OpCodes.Rem_Un, -1, 0, false), (OpCodes.Div, 0, 1, true),
            (OpCodes.Add_Ovf, max, 1, true), (OpCodes.Add_Ovf, 42, -2, false),
            (OpCodes.Add_Ovf_Un, 1, -1, true), (OpCodes.Add_Ovf_Un, 1, -1, false),
            (OpCodes.Sub_Ovf, min, 1, false), (OpCodes.Sub_Ovf, 2, -1, true),
            (OpCodes.Sub_Ovf_Un, 0, -1, false), (OpCodes.Sub_Ovf_Un, 1, -1, true),
            (OpCodes.Mul_Ovf, min, -1, true), (OpCodes.Mul_Ovf, 9, -7, false),
            (OpCodes.Mul_Ovf_Un, 2, -1, false), (OpCodes.Mul_Ovf_Un, 2, -1, true)
        })
        {
            var oracle = new DynamicMethod("MixedNativeFault", typeof(int), Type.EmptyTypes);
            ILGenerator il = oracle.GetILGenerator();
            var bytes = new List<byte>();
            foreach (bool isI32 in new[] { smallFirst, !smallFirst })
            {
                long value = isI32 ? small : native;
                bytes.Add(isI32 ? (byte)0x20 : (byte)0x21);
                for (int i = 0; i < (isI32 ? 4 : 8); i++) bytes.Add(unchecked((byte)(value >> (8 * i))));
                if (!isI32) bytes.Add(0xd3);
                if (wideTarget == (IntPtr.Size == 8))
                {
                    if (isI32) il.Emit(OpCodes.Ldc_I4, small);
                    else
                    {
                        il.Emit(OpCodes.Ldc_I8, native);
                        il.Emit(OpCodes.Conv_I);
                    }
                }
                else if (wideTarget)
                {
                    bool unsignedChecked = opcode == OpCodes.Add_Ovf_Un || opcode == OpCodes.Sub_Ovf_Un ||
                        opcode == OpCodes.Mul_Ovf_Un;
                    il.Emit(OpCodes.Ldc_I8, isI32 && unsignedChecked ? unchecked((uint)small) : value);
                }
                else il.Emit(OpCodes.Ldc_I4, unchecked((int)value));
            }
            il.Emit(opcode); bytes.Add(unchecked((byte)opcode.Value));
            if (wideTarget && opcode != OpCodes.Rem_Un)
            {
                // Observe widening even when the low words agree. Remainder
                // instead inspects the low word for the small divisor.
                il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Ldc_I4_S, (sbyte)32); il.Emit(OpCodes.Shr_Un);
                bytes.AddRange([0x6a, 0x1f, 32, 0x64]);
            }
            il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Ret);
            bytes.AddRange([0x69, 0x2a]);
            int valueResult = 0, fault = 0;
            try { valueResult = oracle.CreateDelegate<Func<int>>()(); }
            catch (DivideByZeroException) { fault = WasmArrays.DivideByZero; }
            catch (OverflowException) { fault = WasmArrays.Overflow; }
            yield return (EntryImages.Build(0, false, maxStack: 2, instructions: bytes.ToArray()), valueResult, fault);
        }
    }

    private static IEnumerable<(byte[] Image, int Expected, int Fault)> CheckedConversionCases(bool wideTarget)
    {
        foreach (var (op, code, value, sourceWide, high) in new (OpCode, byte, long, bool, bool)[]
        {
            (OpCodes.Conv_Ovf_I1, 0xb3, -128, false, false), (OpCodes.Conv_Ovf_I1, 0xb3, -129, false, false),
            (OpCodes.Conv_Ovf_U1, 0xb4, 255, false, false), (OpCodes.Conv_Ovf_U1, 0xb4, -1, false, false),
            (OpCodes.Conv_Ovf_I2, 0xb5, -32768, true, false), (OpCodes.Conv_Ovf_I2, 0xb5, 32768, true, false),
            (OpCodes.Conv_Ovf_U2, 0xb6, 65535, false, false), (OpCodes.Conv_Ovf_U2, 0xb6, 65536, false, false),
            (OpCodes.Conv_Ovf_I4, 0xb7, int.MinValue, true, false), (OpCodes.Conv_Ovf_I4, 0xb7, 0x100000000, true, false),
            (OpCodes.Conv_Ovf_U4, 0xb8, uint.MaxValue, true, false), (OpCodes.Conv_Ovf_U4, 0xb8, -1, true, false),
            (OpCodes.Conv_Ovf_I8, 0xb9, long.MinValue, true, true), (OpCodes.Conv_Ovf_U8, 0xba, -1, true, false),
            (OpCodes.Conv_Ovf_I1_Un, 0x82, 127, false, false), (OpCodes.Conv_Ovf_I1_Un, 0x82, -1, false, false),
            (OpCodes.Conv_Ovf_I2_Un, 0x83, 32768, false, false), (OpCodes.Conv_Ovf_I4_Un, 0x84, -1, true, false),
            (OpCodes.Conv_Ovf_I8_Un, 0x85, -1, false, true), (OpCodes.Conv_Ovf_I8_Un, 0x85, -1, true, false),
            (OpCodes.Conv_Ovf_U1_Un, 0x86, 256, false, false), (OpCodes.Conv_Ovf_U2_Un, 0x87, 65535, true, false),
            (OpCodes.Conv_Ovf_U4_Un, 0x88, -1, false, false), (OpCodes.Conv_Ovf_U8_Un, 0x89, -1, true, true),
            (wideTarget ? OpCodes.Conv_Ovf_I8 : OpCodes.Conv_Ovf_I4, 0xd4, 0x100000001, true, false),
            (wideTarget ? OpCodes.Conv_Ovf_U8 : OpCodes.Conv_Ovf_U4, 0xd5, 0x100000001, true, false),
            (wideTarget ? OpCodes.Conv_Ovf_I8_Un : OpCodes.Conv_Ovf_I4_Un, 0x8a, -1, false, false),
            (wideTarget ? OpCodes.Conv_Ovf_U8_Un : OpCodes.Conv_Ovf_U4_Un, 0x8b, -1, true, false)
        })
        {
            var oracle = new DynamicMethod("CheckedConversion", typeof(int), Type.EmptyTypes);
            ILGenerator il = oracle.GetILGenerator();
            var bytes = new List<byte> { sourceWide ? (byte)0x21 : (byte)0x20 };
            for (int i = 0; i < (sourceWide ? 8 : 4); i++) bytes.Add(unchecked((byte)(value >> (8 * i))));
            if (sourceWide) il.Emit(OpCodes.Ldc_I8, value); else il.Emit(OpCodes.Ldc_I4, (int)value);
            il.Emit(op); bytes.Add(code);
            if (high) { il.Emit(OpCodes.Ldc_I4, 32); il.Emit(OpCodes.Shr_Un); bytes.AddRange([0x1f, 32, 0x64]); }
            il.Emit(OpCodes.Conv_I4); bytes.Add(0x69);
            il.Emit(OpCodes.Ret); bytes.Add(0x2a);
            int result = 0, fault = 0;
            try { result = oracle.CreateDelegate<Func<int>>()(); }
            catch (OverflowException) { fault = WasmArrays.Overflow; }
            yield return (EntryImages.Build(0, false, maxStack: 2, instructions: bytes.ToArray()), result, fault);
        }
    }

    private static IEnumerable<(byte[] Image, int Expected, int Fault)> CheckedFloatConversions(bool wideTarget)
    {
        double signedEnd = wideTarget ? 9223372036854775808.0 : 2147483648.0;
        double unsignedEnd = wideTarget ? 18446744073709551616.0 : 4294967296.0;
        foreach (var (op, code, value, single, high) in new (OpCode, byte, double, bool, bool)[]
        {
            (OpCodes.Conv_Ovf_I1, 0xb3, -128.75, true, false),
            (OpCodes.Conv_Ovf_I1, 0xb3, -129, true, false),
            (OpCodes.Conv_Ovf_I1, 0xb3, 127.999, false, false),
            (OpCodes.Conv_Ovf_I1_Un, 0x82, -12.75, false, false),
            (OpCodes.Conv_Ovf_U1, 0xb4, -0.75, true, false),
            (OpCodes.Conv_Ovf_U1_Un, 0x86, -0.75, false, false),
            (OpCodes.Conv_Ovf_U1, 0xb4, 256, false, false),
            (OpCodes.Conv_Ovf_I2, 0xb5, -32768.999, false, false),
            (OpCodes.Conv_Ovf_I2_Un, 0x83, 32768, false, false),
            (OpCodes.Conv_Ovf_U2, 0xb6, 65535.75, true, false),
            (OpCodes.Conv_Ovf_U2_Un, 0x87, -1, false, false),
            (OpCodes.Conv_Ovf_I4, 0xb7, -2147483648.75, false, false),
            (OpCodes.Conv_Ovf_I4_Un, 0x84, -0.0, false, false),
            (OpCodes.Conv_Ovf_I4, 0xb7, 2147483648.0, false, false),
            (OpCodes.Conv_Ovf_U4, 0xb8, 4294967295.75, false, false),
            (OpCodes.Conv_Ovf_U4_Un, 0x88, double.NaN, false, false),
            (OpCodes.Conv_Ovf_U4, 0xb8, double.NegativeInfinity, false, false),
            (OpCodes.Conv_Ovf_I8, 0xb9, -9223372036854775808.0, false, true),
            (OpCodes.Conv_Ovf_I8, 0xb9, Math.BitDecrement(-9223372036854775808.0), false, true),
            (OpCodes.Conv_Ovf_I8_Un, 0x85, -4294967296.0, false, true),
            (OpCodes.Conv_Ovf_U8, 0xba, Math.BitDecrement(18446744073709551616.0), false, true),
            (OpCodes.Conv_Ovf_U8, 0xba, 18446744073709551616.0, false, true),
            (OpCodes.Conv_Ovf_U8_Un, 0x89, double.PositiveInfinity, true, true),
            (wideTarget ? OpCodes.Conv_Ovf_I8 : OpCodes.Conv_Ovf_I4, 0xd4, Math.BitDecrement(signedEnd), false, wideTarget),
            (wideTarget ? OpCodes.Conv_Ovf_I8 : OpCodes.Conv_Ovf_I4, 0xd4, signedEnd, false, wideTarget),
            (wideTarget ? OpCodes.Conv_Ovf_U8 : OpCodes.Conv_Ovf_U4, 0xd5, Math.BitDecrement(unsignedEnd), false, wideTarget),
            (wideTarget ? OpCodes.Conv_Ovf_U8 : OpCodes.Conv_Ovf_U4, 0xd5, unsignedEnd, false, wideTarget),
            (wideTarget ? OpCodes.Conv_Ovf_I8_Un : OpCodes.Conv_Ovf_I4_Un, 0x8a, -42.5, false, false),
            (wideTarget ? OpCodes.Conv_Ovf_U8_Un : OpCodes.Conv_Ovf_U4_Un, 0x8b, -0.5, false, false)
        })
        {
            var oracle = new DynamicMethod("CheckedFloatConversion", typeof(int), Type.EmptyTypes);
            ILGenerator il = oracle.GetILGenerator();
            var bytes = new List<byte> { single ? (byte)0x22 : (byte)0x23 };
            long bits = single ? BitConverter.SingleToInt32Bits((float)value) : BitConverter.DoubleToInt64Bits(value);
            for (int i = 0; i < (single ? 4 : 8); i++) bytes.Add(unchecked((byte)(bits >> (8 * i))));
            if (single) il.Emit(OpCodes.Ldc_R4, (float)value); else il.Emit(OpCodes.Ldc_R8, value);
            il.Emit(op); bytes.Add(code);
            if (high)
            {
                il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Ldc_I4_S, (sbyte)32); il.Emit(OpCodes.Shr_Un);
                bytes.AddRange([0x6a, 0x1f, 32, 0x64]);
            }
            il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Ret); bytes.AddRange([0x69, 0x2a]);
            int result = 0, fault = 0;
            try { result = oracle.CreateDelegate<Func<int>>()(); }
            catch (OverflowException) { fault = WasmArrays.Overflow; }
            yield return (EntryImages.Build(0, false, maxStack: 2, instructions: bytes.ToArray()), result, fault);
        }
    }

    private static (PeBatch Batch, byte[][] Artifacts) WideNativeOutput()
    {
        var wideInputs = NativeCases().Select(v => v.Image).Concat(NativeArrays().Select(v => v.Image))
            .Concat(WideProgramCases().Select(v => v.Image)).Concat(FaultableIntegerCases().Select(v => v.Image))
            .Concat(MixedNativeFaults(true).Select(v => v.Image))
            .Concat(CheckedConversionCases(wideTarget: true).Select(v => v.Image))
            .Concat(CheckedFloatConversions(true).Select(v => v.Image))
            .Append(File.ReadAllBytes(typeof(Samples.NativeTransport).Assembly.Location)).ToArray();
        var wideNative = PeBatch.Pack(wideInputs, PeHeaderChecks.GraphBudget,
            new WasmTarget(Width: AddressWidth.Bits64, BulkMemory: FeaturePolicy.Required,
                Exceptions: FeaturePolicy.Required).Bind());
        var wideOutput = wideNative.ExecuteScalar();
        return (wideNative, Enumerable.Range(0, wideInputs.Length).Select(wideOutput.Artifact).ToArray());
    }

    // Compare published payloads only, not PE fixtures or machine-specific paths.
    internal static void WriteDeterminismManifest(string path)
    {
        static string Hash(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var (_, cases) = Compile();
        var (_, artifacts) = WideNativeOutput();
        var lines = cases.Select((c, i) => FormattableString.Invariant($"wasm32/{i} {c.Status} {Hash(c.Bytes)}"))
            .Concat(artifacts.Select((bytes, i) => FormattableString.Invariant($"wasm64/{i} 0 {Hash(bytes)}")))
            .Append($"linked 0 {Hash(Link().Module)}");
        File.WriteAllText(path, string.Join('\n', lines) + "\n");
    }

    internal static object Vectors()
    {
        var (batch, cases) = Compile();
        var linked = Link();
        var (wideNative, artifacts) = WideNativeOutput();
        return new { upload = ResidentCompiler.Upload(batch), cases, Bits, Wide, moduleVersions = ModuleVersionVectors(),
            wideNative = new { upload = ResidentCompiler.Upload(wideNative), artifacts },
            stableMethods = StableMethodVectors(),
            linked = new { upload = ResidentCompiler.Upload(linked.Batch), linked.Module, linked.Diagnostics,
                unresolved = MemberBinding.Unresolved, unsupported = SsaRows.Unsupported, expected = ArrayPrograms.Linked() } };
    }

    private static object StableMethodVectors()
    {
        byte[] Make(bool reversed) => EntryImages.Build(0, false, maxStack: 2,
            instructions: [0x28, (byte)(reversed ? 3 : 2), 0, 0, 6,
                0x28, (byte)(reversed ? 2 : 3), 0, 0, 6, 0x58, 0x2a],
            callees: [new(0, [0x19, 0x2a]), new(0, [0x1b, 0x2a])]);
        const int budget = 96;
        var fixture = PeBatch.Pack([Make(false), Make(true), SubstitutedGenericCalls()], budget, new WasmTarget().Bind());
        var tested = fixture.ExecuteScalar();
        uint[][] expected = [[0, 1, 2], [0, 2, 1], [0, 1, 2]];
        uint[] decoded = [3, 3, 2];
        int templateIndex = MethodQueue.DecodedTemplateIndex(budget);
        for (int lane = 0; lane < fixture.Count; lane++)
        {
            if (tested.Graph[lane * tested.GraphWidth + templateIndex] != decoded[lane])
                throw new Exception("Unexpected actual template decoding count");
            var ids = new ScalarWords(tested.MethodIds, lane * tested.MethodIdWidth, tested.MethodIdWidth);
            for (int physical = 0; physical < expected[lane].Length; physical++)
                if (ResidentMethodIds.Stable(ids, (uint)physical) != expected[lane][physical])
                    throw new Exception("The actual pipeline must assign canonical ids when calls arrive in reverse order");
        }
        int entry = tested.GraphWidth - 1 - MethodDirectory.Fields;
        int start = (int)tested.Graph[entry + 2];
        int pc = Enumerable.Range(0, (int)tested.Graph[entry + 3]).First(i =>
            tested.Graph[(start + i) * SsaRows.Stride] == ResidentOps.Call);
        int call = (start + pc) * SsaRows.Stride;
        uint target = tested.Graph[call + SsaRows.Literal];
        uint shape = tested.Graph[call + SsaRows.Arity] & SsaRows.CallShapeMask;
        if (target != 0x06000002u || tested.Graph[call + SsaRows.High] != 2)
            throw new Exception("Missing chosen callee for the negative freeze fixture");
        return new { upload = ResidentCompiler.Upload(fixture), expected, stride = tested.MethodIdWidth,
            ordinalStride = ResidentMethodIds.OrdinalStride, inverse = ResidentMethodIds.InverseField,
            decoded, templateIndex, miss = new { cell = call + SsaRows.High, caller = tested.Graph[entry],
                witness = new ResidentDependencyMiss((uint)pc, 0, target, shape, 3) } };
    }

    private static (ResidentFreeze.View<uint, ScalarWords> Program, ScalarWords Ids) Freeze(ScalarWords graph,
        int capacity, ReadOnlySpan<uint> closure)
    {
        Span<uint> header = stackalloc uint[ResidentFreeze.Width];
        var ids = new ScalarWords(new uint[ResidentMethodIds.Width(capacity)], 0, ResidentMethodIds.Width(capacity));
        ResidentFreeze.Define(ids, graph, default, 0, capacity, closure, header);
        return (new(graph, header), ids);
    }

    private static ResidentSolution.View<uint, ScalarWords> Solve(ResidentFreeze.View<uint, ScalarWords> program,
        ScalarWords live, ScalarWords ids, int capacity)
    {
        var words = new uint[ResidentSolution.Width(capacity)];
        var facts = new ScalarWords(words, 0, words.Length);
        ResidentSolution.Define(facts, program, live, ids);
        return new(facts, ids);
    }

    private static ResidentJobs.View<uint, ScalarWords> Plan(ResidentFreeze.View<uint, ScalarWords> program,
        ResidentSolution.View<uint, ScalarWords> solution)
    {
        Span<uint> rows = stackalloc uint[ResidentJobs.Width];
        ResidentJobs.Define(default(ScalarWords), program, solution, 1u, rows);
        return new(rows);
    }

    private static void Lower(ScalarWords dst, ResidentFreeze.View<uint, ScalarWords> program, ScalarWords live,
        ResidentSolution.View<uint, ScalarWords> solution, Span<uint> status)
    {
        var jobs = Plan(program, solution);
        MemoryPlacement.Define(dst, program, live, solution, jobs);
        RegisterPlan.Define(dst, program, solution, jobs, status);
    }

    private static (uint M0, uint M1, uint M2, uint M3, uint Rid, uint Shape)[] VerifyLinkedMethodIds(
        ImportResult result, int lane, byte[][] modules)
    {
        var versions = modules.Select(ExpectedModuleVersion).ToArray();
        var bases = new uint[modules.Length];
        for (int i = 1; i < bases.Length; i++) bases[i] = bases[i - 1] + (uint)modules[i - 1].Length / 14;
        int end = (lane + 1) * result.GraphWidth - 1, count = (int)result.Graph[end];
        var ids = new ScalarWords(result.MethodIds, lane * result.MethodIdWidth, result.MethodIdWidth);
        var expected = new (uint, uint, uint, uint, uint, uint)[count];
        var byId = new (uint, uint, uint, uint, uint, uint)[count];
        for (int i = 0; i < count; i++)
        {
            int entry = end - (i + 1) * MethodDirectory.Fields;
            uint global = result.Graph[entry] & 0xffffffu;
            int slot = Array.FindLastIndex(bases, basis => basis < global);
            var v = versions[slot];
            expected[i] = (v[1], v[2], v[3], v[4], global - bases[slot],
                result.Graph[entry + 1] & SsaRows.CallSubstitutionMask);
            uint id = ResidentMethodIds.Stable(ids, (uint)i);
            if (id >= count || ResidentMethodIds.Physical(ids, id) != i)
                throw new Exception("Frozen identity maps are not inverse dense permutations");
            byId[id] = expected[i];
        }
        Array.Sort(expected);
        if (!byId.SequenceEqual(expected)) throw new Exception("Methods were not ordered by semantic key");
        return byId;
    }

    private static void VerifyUnlinkedMethodIds()
    {
        const int capacity = 40, width = capacity * (SsaRows.Stride + MethodDirectory.Fields) + 1;
        var random = new Random(12018);
        var keys = Enumerable.Range(0, 37).Select(i => (Rid: (uint)(1 + i / 4), Shape: (uint)(i % 4) << 16)).ToArray();
        var physical = keys.ToArray();
        for (int pass = 0; pass < 48; pass++)
        {
            if (pass != 0) random.Shuffle(physical.AsSpan());
            var graph = new uint[width];
            graph[^1] = (uint)physical.Length;
            for (int i = 0; i < physical.Length; i++)
            {
                int entry = width - 1 - (i + 1) * MethodDirectory.Fields;
                graph[entry] = 0x06000000 | physical[i].Rid;
                graph[entry + 1] = physical[i].Shape;
                graph[entry + 2] = (uint)i;
                graph[entry + 3] = 1;
            }
            var (program, ids) = Freeze(new ScalarWords(graph, 0, width), capacity, [0u, 1u]);
            if (program.Prior != 0 || program.Count != physical.Length)
                throw new Exception("Valid semantic keys failed freeze");
            for (int i = 0; i < physical.Length; i++)
                if (physical[ResidentMethodIds.Physical(ids, (uint)i)] != keys[i] ||
                    ResidentMethodIds.Stable(ids, ResidentMethodIds.Physical(ids, (uint)i)) != i)
                    throw new Exception("Discovery order changed a frozen method id");

            // Inject the same declared key at two body ordinals.
            graph[width - 1 - 2 * MethodDirectory.Fields] = graph[width - 1 - MethodDirectory.Fields];
            graph[width - 2 * MethodDirectory.Fields] = graph[width - MethodDirectory.Fields];
            var duplicate = Freeze(new ScalarWords(graph, 0, width), capacity, [0u, 1u]).Program;
            if (duplicate.Prior != ResidentFreeze.DuplicateIdentity || duplicate.Count != 0)
                throw new Exception("Duplicate semantic method key acquired a physical tie-break");
        }
    }

    private static void VerifyWorkerScratchIsolation()
    {
        const int stride = SsaRows.Stride, offset = stride;
        var slots = new uint[3 * stride];
        slots[offset + SsaRows.Literal] = 0x06000001;
        slots[offset + stride + SsaRows.Literal] = 0x06000002;
        slots[offset + SsaRows.In] = 1;
        slots[offset] = ResidentOps.Call;
        var op = new ScalarWords(slots, 0, slots.Length);
        var body = new WordWindow<uint, ScalarWords>(op, offset, stride);
        var identities = ScalarWords.Source(new uint[ImageCatalog.Width], 0, ImageCatalog.Width);
        var origin = new uint[ImageCatalog.Width];
        origin[2] = 100;
        var bind = new MemberBinding.Bind<uint, ScalarWords, ScalarSlice>(identities, new([0]), origin, body, 1);
        Span<uint> status = stackalloc uint[1];
        foreach (uint pc in new uint[] { 1, 0x40000000, uint.MaxValue })
        {
            slots[offset + SsaRows.Queue] = pc;
            var snapshot = (uint[])slots.Clone();
            status[0] = 0;
            bind.Apply(0, status);
            if (status[0] != MemberBinding.InvalidCallSite || !slots.SequenceEqual(snapshot))
                throw new Exception("A template call escaped its own graph window");
        }
        slots[offset + SsaRows.Queue] = 0;
        status[0] = 0;
        bind.Apply(0, status);
        if (status[0] != 0 || slots[offset + SsaRows.Literal] != 0x06000065 ||
            slots[offset + stride + SsaRows.Literal] != 0x06000002)
            throw new Exception("A checked local call was not resolved inside its own graph window");
    }

    private static void VerifyDiagnosticProjection()
    {
        uint[] names = [0, 0x06000001, 40, 4, 48, 8, 0, 0, 0, 0, 0];
        var origins = new ScalarWords((uint[])names.Clone(), 0, names.Length);
        var modules = ScalarWords.Source([0, 2, 100, 0, 200, 1], 0, 6);
        uint[] frozen = [ResidentFreeze.UndeclaredCall, 0, 0, 0, 0, 5, 0x060000cc, 7, 9];
        FreezeDiagnosticProjection.Define(origins, modules, 3, frozen);
        if (Enumerable.Range(0, names.Length).Any(i => origins.Load((uint)i) != names[i]))
            throw new Exception("Projection changed earlier diagnostics when freeze had no caller");
        frozen[4] = 0x06000067;
        FreezeDiagnosticProjection.Define(origins, modules, 3, frozen);
        uint[] expected = [1, 0x06000003, 0, 0, 0, 0, 5, 2, 0x06000004, 7, 9];
        if (Enumerable.Range(0, expected.Length).Any(i => origins.Load((uint)i) != expected[i]))
            throw new Exception("Projection did not preserve the exact linked call-site assembly and local tokens");
    }

    private static void VerifyFreezeGate()
    {
        const int capacity = PeHeaderChecks.GraphBudget;
        var imported = PeBatch.Pack([Entry(ExceptionPrograms.FinallyViaCall)], capacity).ExecuteScalar();
        int end = imported.GraphWidth - 1, method = end - MethodDirectory.Fields;
        uint token = imported.Graph[method];
        int start = (int)imported.Graph[method + 2], length = (int)imported.Graph[method + 3];
        int pc = Enumerable.Range(0, length).First(i =>
        {
            int row = (start + i) * SsaRows.Stride;
            return imported.Graph[row] == ResidentOps.Call && imported.Graph[row + SsaRows.In] != 0;
        });
        int call = (start + pc) * SsaRows.Stride + SsaRows.High;
        if (imported.Closure[0] != 0 || imported.Graph[end] < 2 || imported.Graph[call] == 1)
            throw new Exception("Missing direct-call freeze fixture");

        void Check(uint expected, uint origin = 0, uint offset = 0, int index = -1, uint replacement = 0)
        {
            var data = (uint[])imported.Graph.Clone();
            if (index >= 0) data[index] = replacement;
            var graph = new ScalarWords(data, 0, data.Length);
            Span<uint> header = stackalloc uint[ResidentFreeze.Width];
            var ids = new ScalarWords(new uint[ResidentMethodIds.Width(capacity)], 0, ResidentMethodIds.Width(capacity));
            ResidentFreeze.Define(ids, graph, default, 0, capacity, imported.Closure, header);
            var program = new ResidentFreeze.View<uint, ScalarWords>(graph, header);
            if (program.Prior != expected || program.Count != (expected == 0 ? imported.Graph[end] : 0) ||
                header[4] != origin || header[5] != offset)
                throw new Exception("Freeze did not publish the checked directory or the first failed declaration");
            if (expected == ResidentFreeze.UndeclaredCall)
            {
                uint target = imported.Graph[call - SsaRows.High + SsaRows.Literal];
                uint shape = imported.Graph[call - SsaRows.High + SsaRows.Arity] & SsaRows.CallShapeMask;
                if (header[6] != target || header[7] != shape || header[8] != replacement)
                    throw new Exception("Freeze lost the requested declaration or failed selection");
                var originRow = new uint[DiagnosticOriginRow.Width];
                originRow[1] = origin;
                originRow[6] = offset;
                originRow[8] = target;
                originRow[9] = shape;
                originRow[10] = replacement;
                var failure = imported with { Publication = [expected, 0], Origins = originRow };
                var diagnostic = failure.Diagnostic(0);
                var report = new ResidentCompilationException(diagnostic!).Message;
                if (diagnostic?.DependencyMiss != new ResidentDependencyMiss(offset, 0, target, shape, replacement) ||
                    !report.Contains($"IL_{offset:X4}", StringComparison.Ordinal) ||
                    !report.Contains("DirectCallDeclaration", StringComparison.Ordinal))
                    throw new Exception("Publication lost the dependency miss witness");
            }

            var masks = new uint[capacity];
            Array.Fill(masks, 42u);
            var live = new ScalarWords(masks, 0, capacity);
            ReferenceLiveness.Define(live, program);
            if (expected != 0 && masks.Any(mask => mask != 42))
                throw new Exception("Liveness ran after a failed freeze");
            var solution = Solve(program, live, ids, capacity);
            var lowered = new uint[RegisterPlan.Width(capacity)];
            Span<uint> status = stackalloc uint[2];
            Lower(new ScalarWords(lowered, 0, lowered.Length), program, live, solution, status);
            if (solution.Prior != expected || status[0] != expected || (lowered[^1] == 0) != (expected != 0))
                throw new Exception("An invalid freeze reached the solver or lowered publication");
        }

        Check(0);
        Check(ResidentFreeze.UndeclaredCall, token, (uint)pc, call, 0);
        Check(ResidentFreeze.UndeclaredCall, token, (uint)pc, call, imported.Graph[end] + 1);
        Check(ResidentFreeze.UndeclaredCall, token, (uint)pc, call, 1); // in range, but the wrong declaration
        Check(ResidentFreeze.InvalidDirectory, token, index: method + 3, replacement: uint.MaxValue);
        Check(ResidentFreeze.InvalidDirectory, token, index: method + 2, replacement: 1);
        Check(ResidentFreeze.InvalidDirectory, index: end, replacement: uint.MaxValue);

        var unexplained = (uint[])imported.Graph.Clone();
        unexplained[end - 2 * MethodDirectory.Fields + MethodDirectory.Cause] = 0;
        var (checkedGraph, idsForDemand) = Freeze(new ScalarWords(unexplained, 0, unexplained.Length),
            capacity, imported.Closure);
        var liveForDemand = new ScalarWords(new uint[capacity], 0, capacity);
        ReferenceLiveness.Define(liveForDemand, checkedGraph);
        var solved = Solve(checkedGraph, liveForDemand, idsForDemand, capacity);
        var rejected = Plan(checkedGraph, solved);
        if (checkedGraph.Prior != 0 || solved.Prior != 0 || rejected.Status != ResidentJobs.Unrooted || rejected.Count != 0)
            throw new Exception("Planning must withhold a frozen body without a root or verified incoming demand");

        // A valid index and matching MethodDef are not enough: change only
        // the closed instantiation while keeping the arity and token equal.
        var generic = PeBatch.Pack([Entry(GenericPrograms.EchoTwoWidths)], capacity).ExecuteScalar();
        int genericEnd = generic.GraphWidth - 1;
        int EntryAt(int index) => genericEnd - (index + 1) * MethodDirectory.Fields;
        var directCalls = Enumerable.Range(0, (int)generic.Graph[EntryAt(0) + 3])
            .Select(i => (Pc: i, Row: ((int)generic.Graph[EntryAt(0) + 2] + i) * SsaRows.Stride))
            .Where(site => generic.Graph[site.Row + SsaRows.In] != 0 && generic.Graph[site.Row] == ResidentOps.Call)
            .ToArray();
        var different = (from first in directCalls
                         from second in directCalls
                         where generic.Graph[first.Row + SsaRows.High] != generic.Graph[second.Row + SsaRows.High] &&
                            generic.Graph[first.Row + SsaRows.Literal] == generic.Graph[second.Row + SsaRows.Literal]
                         select (first, second)).First();
        int firstTarget = different.first.Row + SsaRows.High, secondTarget = different.second.Row + SsaRows.High;
        var genericGraph = new ScalarWords(generic.Graph, 0, generic.GraphWidth);
        Span<uint> genericHeader = stackalloc uint[ResidentFreeze.Width];
        var genericIds = new ScalarWords(new uint[ResidentMethodIds.Width(capacity)], 0, ResidentMethodIds.Width(capacity));
        ResidentFreeze.Define(genericIds, genericGraph, default, 0, capacity, generic.Closure, genericHeader);
        if (genericHeader[0] != 0) throw new Exception("Valid closed calls did not freeze");
        generic.Graph[firstTarget] = generic.Graph[secondTarget];
        ResidentFreeze.Define(genericIds, genericGraph, default, 0, capacity, generic.Closure, genericHeader);
        if (genericHeader[0] != ResidentFreeze.UndeclaredCall || genericHeader[1] != 0 ||
            genericHeader[4] != generic.Graph[EntryAt(0)] || genericHeader[5] != different.first.Pc)
            throw new Exception("Freeze accepted a call to a different closed instantiation of the same MethodDef");
    }

    private static void VerifyLifetimePlan()
    {
        const int capacity = PeHeaderChecks.GraphBudget;
        var data = PeBatch.Pack([Entry(ArrayPrograms.LoopAlias)], capacity).ExecuteScalar();
        var graph = new ScalarWords(data.Graph, 0, data.GraphWidth);
        var masks = new uint[capacity];
        var live = new ScalarWords(masks, 0, capacity);
        var (program, ids) = Freeze(graph, capacity, data.Closure);
        ReferenceLiveness.Define(live, program);
        int site = Array.FindIndex(masks, mask => mask != 0);
        if (site < 0) throw new Exception("Missing loop lifetime");
        void Check(uint expected)
        {
            var words = new uint[RegisterPlan.Width(capacity)];
            Span<uint> status = stackalloc uint[2];
            var solution = Solve(program, live, ids, capacity);
            if (solution.Ownership(0).Error != expected)
                throw new Exception("The semantic solution did not validate lifetime support");
            int allocation = Enumerable.Range(0, capacity).First(i =>
                data.Graph[i * SsaRows.Stride] == ResidentOps.NewArray &&
                data.Graph[i * SsaRows.Stride + SsaRows.In] != 0);
            int actionAt = allocation * LowPlan.Stride + LowPlan.RegionActions;
            int rootsAt = allocation * LowPlan.Stride + LowPlan.High;
            var dst = new ScalarWords(words, 0, words.Length);
            var jobs = Plan(program, solution);
            MemoryPlacement.Define(dst, program, live, solution, jobs);
            uint placed = words[actionAt], retained = words[rootsAt];
            const uint mustPlace = LowPlan.RewindBefore | LowPlan.RestoreOnFault;
            if (expected == 0 ? (placed & mustPlace) != mustPlace : placed != 0 || jobs.Count != 0)
                throw new Exception("Ownership must be verified and placed before lowering");
            RegisterPlan.Define(dst, program, solution, jobs, status);
            if (status[0] != expected || (words[^1] == 0) != (expected != 0))
                throw new Exception("Lifetime verification did not gate publication");
            if (expected != 0) return;
            if (words[actionAt] != placed || words[rootsAt] != retained)
                throw new Exception("Lowering overwrote the published ownership placement");
            bool allocated = false, returned = false;
            for (int row = 0; row < capacity * LowPlan.Stride; row += LowPlan.Stride)
            {
                uint action = words[row + LowPlan.RegionActions];
                if (words[row] == ResidentOps.NewArray)
                {
                    const uint required = LowPlan.RewindBefore | LowPlan.RestoreOnFault;
                    if ((action & required) != required) throw new Exception("Allocation lost its planned cleanup");
                    allocated = true;
                }
                if (words[row] != ResidentOps.Return) continue;
                if ((action & LowPlan.RestoreOnReturn) == 0)
                    throw new Exception("Return lost its planned cleanup");
                returned = true;
            }
            if (!allocated || !returned) throw new Exception("Missing cleanup plan witnesses");
        }
        Check(0);
        masks[site] = 0;
        Check(FrameOwnership.InvalidPlan);
        masks[site] = uint.MaxValue;
        Check(FrameOwnership.InvalidPlan);
    }

    private static void VerifyOperationGate()
    {
        const int capacity = PeHeaderChecks.GraphBudget;
        void Check(byte[] image, Func<uint[], int> find, Action<uint[], int> change)
        {
            var imported = PeBatch.Pack([image], capacity).ExecuteScalar();
            int row = find(imported.Graph);
            if (imported.Closure[0] != 0 || row < 0) throw new Exception("Missing verified IR fixture");
            var graph = new ScalarWords(imported.Graph, 0, imported.GraphWidth);
            var live = new ScalarWords(new uint[capacity], 0, capacity);
            var lowered = new uint[RegisterPlan.Width(capacity)];
            Span<uint> status = stackalloc uint[2];
            change(imported.Graph, row);
            var (program, ids) = Freeze(graph, capacity, imported.Closure);
            var solution = Solve(program, live, ids, capacity);
            Lower(new ScalarWords(lowered, 0, lowered.Length), program, live, solution, status);
            if (status[0] != RegisterPlan.InvalidOperation || lowered[^1] != 0)
                throw new Exception("Unlowerable IR must not reach publication");
        }
        foreach (uint unsupported in new[] { ResidentOps.Throw, ResidentOps.DeferredNumeric, uint.MaxValue, 0u })
            Check(EntryImages.Build(42, false), _ => 0, (graph, row) => graph[row + SsaRows.Kind] = unsupported);
        int Find(uint[] graph, uint kind)
        {
            for (int row = 0; row < graph.Length - SsaRows.Stride; row += SsaRows.Stride)
                if (graph[row + SsaRows.Kind] == kind && graph[row + SsaRows.In] != 0)
                    return row;
            return -1;
        }
        byte[] overflow = EntryImages.Build(0, false, maxStack: 2, instructions: [0x17, 0x17, 0xd8, 0x2a]);
        Check(overflow, graph => Find(graph, ResidentOps.MultiplyOvf),
            (graph, row) => graph[row + SsaRows.Right] = uint.MaxValue);
        byte[] conversion = EntryImages.Build(0, false, maxStack: 1, instructions: [0x17, 0xb7, 0x2a]);
        Check(conversion, graph => Find(graph, ResidentOps.ConvertOvf),
            (graph, row) => graph[row + SsaRows.Storage] = uint.MaxValue);
        Check(conversion, graph => Find(graph, ResidentOps.ConvertOvf),
            (graph, row) => graph[row + SsaRows.Left] = uint.MaxValue);
        byte[] division = EntryImages.Build(0, false, maxStack: 2, instructions: [0x17, 0x17, 0x5b, 0x2a]);
        Check(division, graph => Find(graph, ResidentOps.Divide),
            (graph, row) => graph[row + SsaRows.Left] = 0);
        Check(division, graph => Find(graph, ResidentOps.Divide),
            (graph, row) => graph[row + SsaRows.Right] = uint.MaxValue);
        Check(Entry(ExceptionPrograms.SimpleFinallyOnLeave), graph => Find(graph, ResidentOps.EndFinally),
            (graph, row) => graph[row + SsaRows.First] = 0);
        var nested = Entry(ExceptionPrograms.NestedFinallyOnLeave);
        Check(nested, graph => Find(graph, ResidentOps.EndFinally),
            (graph, row) => graph[row + SsaRows.FinallyResumeSelector] = 2);
        Check(nested, graph => Find(graph, ResidentOps.Leave),
            (graph, row) => graph[row + SsaRows.InnerFinallyTarget] = uint.MaxValue);
    }

    private static void VerifyHostContract(byte[] ordinary, byte[] requiresEh, byte[] requiresAll, int expected)
    {
        string file = Path.GetTempFileName();
        try
        {
            (int ExitCode, string Output, string Error) Run(byte[] bytes, bool disableEh = false)
            {
                File.WriteAllBytes(file, bytes);
                var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true };
                if (disableEh) start.ArgumentList.Add("--no-experimental-wasm-exnref");
                start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "tools", "run-resident.mjs"));
                start.ArgumentList.Add(file);
                using var node = Process.Start(start)!;
                var output = node.StandardOutput.ReadToEndAsync();
                var error = node.StandardError.ReadToEndAsync();
                if (!node.WaitForExit(10000))
                {
                    node.Kill();
                    throw new Exception("Resident host did not finish");
                }
                return (node.ExitCode, output.GetAwaiter().GetResult().Trim(), error.GetAwaiter().GetResult());
            }

            string value = expected.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (Run(ordinary, disableEh: true) != (0, value, "") || Run(requiresAll) != (0, value, ""))
                throw new Exception("Resident host failed to run a module with supported capabilities");

            var unsupported = Run(requiresEh, disableEh: true);
            if (unsupported.ExitCode != 1 || unsupported.Output.Length != 0 ||
                !unsupported.Error.Contains("Resident module requires unsupported exnref exception handling", StringComparison.Ordinal))
                throw new Exception($"Resident host accepted or misdiagnosed an unavailable capability: {unsupported}");

            var inconsistent = (byte[])requiresEh.Clone();
            inconsistent[^1] = 2; // Claims use of a feature missing from the minimum contract.
            var invalid = Run(inconsistent);
            if (invalid.ExitCode != 1 || invalid.Output.Length != 0 ||
                !invalid.Error.Contains("Unknown resident ABI or feature contract", StringComparison.Ordinal))
                throw new Exception($"Resident host accepted or misdiagnosed an invalid contract: {invalid}");
        }
        finally { File.Delete(file); }
    }

    private static void VerifyDiagnosticNames()
    {
        byte[] image = EntryImages.Build(0, wideHeaps: true, instructions: [0xff], entryName: "Ma\u00f1ana");
        static ResidentDiagnostic Read(byte[] bytes)
        {
            try { ResidentCompiler.CompileWasm(bytes); }
            catch (ResidentCompilationException error) { return error.Diagnostic; }
            throw new Exception("Invalid diagnostic fixture was accepted");
        }

        var named = Read(image);
        if (named.Origin is not { AssemblyIndex: 0, MethodToken: 0x06000001, AssemblyName: "Entry", MethodName: "Ma\u00f1ana" })
            throw new Exception("Diagnostic did not read a wide UTF-8 name: " + JsonSerializer.Serialize(named));
        int offset = image.AsSpan().IndexOf("Ma\u00f1ana"u8);
        if (offset < 0) throw new Exception("Missing diagnostic fixture name");
        image[offset] = 0xff;
        var invalid = Read(image);
        if (invalid.Id != named.Id || invalid.Origin != named.Origin with { MethodName = null })
            throw new Exception("Invalid UTF-8 hid a diagnostic or changed its origin");
    }

    internal static void Run()
    {
        CheckCanonicalFloatStore();
        VerifyDiagnosticNames();
        VerifyUnlinkedMethodIds();
        VerifyFreezeGate();
        VerifyDiagnosticProjection();
        VerifyWorkerScratchIsolation();
        VerifyLifetimePlan();
        VerifyOperationGate();
        var linked = Link().Module;
        int linkedValue = ArrayPrograms.Linked();
        var managed = PeBatch.Pack([File.ReadAllBytes(typeof(Radix).Assembly.Location)]).ExecuteScalar();
        if (managed.Closure[0] != 0 || managed.Graph[^1] != 5)
            throw new Exception("Managed sorter did not close over its five methods");
        var (_, cases) = Compile();
        byte[] image = File.ReadAllBytes(typeof(Fixture).Assembly.Location);
        byte[] module = ResidentCompiler.CompileWasm(image);
        if (!module.SequenceEqual(cases[0].Bytes)) throw new Exception("Placement changed module bytes");
        // The ABI section must distinguish the actual instruction subset
        // from a caller-requested minimum host capability.
        byte[] CheckCapabilities(WasmTarget target, byte[] expected)
        {
            var bytes = ResidentCompiler.CompileWasm(image, target);
            int name = bytes.AsSpan().LastIndexOf("il2native"u8);
            if (name < 0 || !bytes.AsSpan(name + 9).SequenceEqual(expected))
                throw new Exception("Incorrect WASM host capability contract");
            return bytes;
        }
        CheckCapabilities(new(), [1, 1, 32, 0, 0]);
        CheckCapabilities(new(Memory64: FeaturePolicy.Required), [1, 1, 32, 1, 0]);
        CheckCapabilities(new(BulkMemory: FeaturePolicy.Required), [1, 1, 32, 2, 0]);
        byte[] requiresEh = CheckCapabilities(new(Exceptions: FeaturePolicy.Required), [1, 1, 32, 4, 0]);
        byte[] requiresAll = CheckCapabilities(new(Width: AddressWidth.Bits64, BulkMemory: FeaturePolicy.Required,
            Exceptions: FeaturePolicy.Required), [1, 1, 64, 7, 1]);
        // A wasm32 module may still require a memory64-capable host. The
        // incompatible reverse case cannot be published.
        bool incompatible = false;
        try { ResidentCompiler.CompileWasm(image, new(Width: AddressWidth.Bits64, Memory64: FeaturePolicy.Forbidden)); }
        catch (NotSupportedException ex) when (ex.Message == "wasm64 requires memory64 for linear memory") { incompatible = true; }
        if (!incompatible) throw new Exception("Forbidden memory64 was accepted for a wasm64 module");
        if (requiresEh.AsSpan().SequenceEqual(module))
            throw new Exception("A required host feature did not change the artifact contract");
        VerifyHostContract(module, requiresEh, requiresAll, cases[0].Expected);
        var shortBuffer = PeBatch.Pack([image], target: new WasmTarget().Bind(), outputBytes: 64).ExecuteScalar();
        if (shortBuffer.Publication is not [ResidentWasm.OutputFull, 0] || shortBuffer.Diagnostics[0] != 1 ||
            shortBuffer.Diagnostic(0)?.Origin is not null)
            throw new Exception("Partial module published");
        byte[] wide = ResidentCompiler.CompileWasm(image, new WasmTarget(Width: AddressWidth.Bits64,
            InitialPages: 2, MaximumPages: 3, Exceptions: FeaturePolicy.Forbidden, BulkMemory: FeaturePolicy.Forbidden));
        // The peak is two 136-element arrays and one 256-element histogram.
        const int peak = 4 * (137 + 137 + 257);
        byte[] sorter = File.ReadAllBytes(typeof(Radix).Assembly.Location);
        byte[] exact = ResidentCompiler.CompileWasm(sorter, new WasmTarget(StackBytes: peak));
        byte[] shortRegion = ResidentCompiler.CompileWasm(sorter, new WasmTarget(StackBytes: peak - 1));
        byte[] rewind = ResidentCompiler.CompileWasm(Entry(ArrayPrograms.LoopAllocation),
            new WasmTarget(StackBytes: 804));
        var limits = new[] {
            (Program: (Func<int>)ArrayPrograms.Returned, Bytes: 24008),
            (Program: (Func<int>)ArrayPrograms.ReturnedAlias, Bytes: 24008),
            (Program: (Func<int>)ArrayPrograms.SwitchBorrow, Bytes: 24008),
            (Program: (Func<int>)ArrayPrograms.WideBorrow, Bytes: 24008),
            (Program: (Func<int>)ArrayPrograms.Transfer, Bytes: 20004),
            (Program: (Func<int>)ArrayPrograms.CallerAlias, Bytes: 24008),
            (Program: (Func<int>)ArrayPrograms.LastUse, Bytes: 12004),
            (Program: (Func<int>)ArrayPrograms.RecursiveTransfer, Bytes: 12004),
            (Program: (Func<int>)ArrayPrograms.Direct, Bytes: 20004),
            (Program: (Func<int>)ArrayPrograms.Wrapped, Bytes: 20004),
            (Program: (Func<int>)ArrayPrograms.LoopAlias, Bytes: 32008),
            (Program: (Func<int>)ArrayPrograms.Gaps, Bytes: 20008),
            (Program: (Func<int>)ArrayPrograms.StackRoots, Bytes: 20)
        }.Select(pair => new {
            pair.Bytes, Expected = pair.Program(),
            Fit = ResidentCompiler.CompileWasm(Entry(pair.Program), new WasmTarget(StackBytes: pair.Bytes)),
            Short = ResidentCompiler.CompileWasm(Entry(pair.Program), new WasmTarget(StackBytes: pair.Bytes - 1)),
            Wide = ResidentCompiler.CompileWasm(Entry(pair.Program), new WasmTarget(Width: AddressWidth.Bits64, StackBytes: pair.Bytes))
        }).ToArray();
        int loopValue = ArrayPrograms.LoopAllocation();
        var invalidLayout = PeBatch.Pack([sorter], target: new WasmTarget(StackBase: 0).Bind()).ExecuteScalar();
        if (invalidLayout.Publication is not [20, 0]) throw new Exception("Null region base accepted");
        byte[] wideSort = ResidentCompiler.CompileWasm(sorter, new WasmTarget(Width: AddressWidth.Bits64,
            StackBytes: peak, BulkMemory: FeaturePolicy.Forbidden));
        var native64 = NativeCases().Select(input => new {
            Expected = input.Wide, Bytes = ResidentCompiler.CompileWasm(input.Image, new WasmTarget(Width: AddressWidth.Bits64))
        }).ToArray();
        var wideArrays = NativeArrays().Select(input => new { Fault = input.WideFault,
            Bytes = ResidentCompiler.CompileWasm(input.Image, new WasmTarget(Width: AddressWidth.Bits64))
        }).ToArray();
        byte[] nativeLibrary = File.ReadAllBytes(typeof(Samples.NativeTransport).Assembly.Location);
        var leavePlans = new[] { (Retain: false, Bytes: 404, Expected: 100), (Retain: true, Bytes: 808, Expected: 17) }
            .Select(test =>
            {
                var input = LeaveWithArray(test.Retain);
                return new { test.Bytes, test.Expected,
                    Exact = ResidentCompiler.CompileWasm(input, new WasmTarget(StackBytes: test.Bytes)),
                    Short = ResidentCompiler.CompileWasm(input, new WasmTarget(StackBytes: test.Bytes - 1)) };
            }).ToArray();
        var divisionRegion = ResidentCompiler.CompileWasm(Entry(ExceptionPrograms.ArrayThenDivide), new WasmTarget(StackBytes: 8));
        var nativeLibrary32 = ResidentCompiler.CompileWasm(nativeLibrary);
        var nativeLibrary64 = ResidentCompiler.CompileWasm(nativeLibrary, new WasmTarget(Width: AddressWidth.Bits64));
        var widePrograms = WideProgramCases().Select(test => (test.Image, test.Expected, Fault: 0))
            .Concat(FaultableIntegerCases()).Concat(MixedNativeFaults(true)).Concat(CheckedConversionCases(wideTarget: true)).Concat(CheckedFloatConversions(true))
            .Select(test => new { test.Expected, test.Fault,
            Bytes = ResidentCompiler.CompileWasm(test.Image, new WasmTarget(Width: AddressWidth.Bits64))
        }).ToArray();
        var start = new ProcessStartInfo("node") { RedirectStandardInput = true };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add("""
            const assert = require('node:assert/strict');
            const {linked,linkedValue,Bits,Wide,limits,cases,wide,exact,shortRegion,wideSort,rewind,loopValue,native64,nativeLibrary32,nativeLibrary64,wideArrays,leavePlans,widePrograms,divisionRegion} = JSON.parse(require('fs').readFileSync(0, 'utf8'));
            function run(bytes, expected, memory, fault = 0, repeat = 2, limit = 32768) {
                const mod = new WebAssembly.Module(Buffer.from(bytes,'base64'));
                const instance = new WebAssembly.Instance(mod, {env:{memory}});
                assert.equal(WebAssembly.Module.customSections(mod,'il2native').length, 1);
                const e = instance.exports;
                e.start();
                for (let i = 0; i < repeat; i++) {
                    new Uint8Array(memory.buffer).fill(0xa5);
                    assert.equal(e.main(), expected);
                    assert.equal(e.fault?.value ?? 0, fault);
                    if (fault) assert.ok(e.faultOffset.value > 0 || e.faultMethod.value > 0);
                    const bytes = new Uint8Array(memory.buffer);
                    assert.equal(bytes[32767], 0xa5);
                    if (limit < 32768) assert.equal(bytes[32768 + limit], 0xa5);
                }
            }
            for (const test of cases)
                if (!test.Status && !test.Library) run(test.Bytes, test.Expected, new WebAssembly.Memory({initial:1}), test.Fault, test.Fault ? 150 : 2);
            const batch = new WebAssembly.Instance(new WebAssembly.Module(Buffer.from(cases[1].Bytes,'base64')),
                {env:{memory:new WebAssembly.Memory({initial:1})}}).exports;
            batch.start();
            assert.equal(batch.twice(-21), -42);
            assert.equal(batch.nothing(), undefined);
            assert.equal(batch['δοκιμή'](20), 41);
            for (const test of [cases[0], cases.find(t => t.Library)]) {
                const mod = new WebAssembly.Module(Buffer.from(test.Bytes, 'base64'));
                const e = new WebAssembly.Instance(mod,{env:{memory:new WebAssembly.Memory({initial:1})}}).exports;
                assert.equal('main' in e, !test.Library);
                e.start();
                for (const [x,n,y] of Bits) assert.equal(e['bits_λ'](x,n),y);
                for (const [x,n,y] of Wide) assert.equal(e.wide_64(+n,BigInt(x)),BigInt(y));
            }
            for (const t of limits) {
                run(t.Fit, t.Expected, new WebAssembly.Memory({initial:1}), 0, 3, t.Bytes);
                run(t.Short, 0, new WebAssembly.Memory({initial:1}), 2, 3, t.Bytes - 1);
                run(t.Wide, t.Expected, new WebAssembly.Memory({address:'i64', initial:1n}), 0, 3, t.Bytes);
            }
            run(linked, linkedValue, new WebAssembly.Memory({initial:1}));
            for (const t of leavePlans) {
                run(t.Exact, t.Expected, new WebAssembly.Memory({initial:1}), 0, 3, t.Bytes);
                run(t.Short, 0, new WebAssembly.Memory({initial:1}), 2, 3, t.Bytes - 1);
            }
            run(exact, cases[1].Expected, new WebAssembly.Memory({initial:1}), 0, 12, 2124);
            run(shortRegion, 0, new WebAssembly.Memory({initial:1}), 2, 12, 2123);
            run(rewind, loopValue, new WebAssembly.Memory({initial:1}), 0, 3, 804);
            for (const t of native64) run(t.Bytes, t.Expected, new WebAssembly.Memory({address:'i64', initial:1n}));
            for (const t of wideArrays) run(t.Bytes, 0, new WebAssembly.Memory({address:'i64', initial:1n}), t.Fault);
            for (const [i, t] of widePrograms.entries()) {
                try { run(t.Bytes, t.Expected, new WebAssembly.Memory({address:'i64', initial:1n}), t.Fault); }
                catch (error) { throw new Error('wasm64 case ' + i, {cause: error}); }
            }
            run(divisionRegion, 0, new WebAssembly.Memory({initial:1}), 5, 20, 8);
            run(wideSort, cases[1].Expected, new WebAssembly.Memory({address:'i64', initial:1n}));
            run(wide, cases[0].Expected, new WebAssembly.Memory({address:'i64', initial:2n, maximum:3n}));
            const narrowExports = new WebAssembly.Instance(new WebAssembly.Module(Buffer.from(nativeLibrary32, 'base64')),
                {env:{memory:new WebAssembly.Memory({initial:1})}}).exports;
            narrowExports.start();
            assert.equal(narrowExports.native_i(-2147483648), -2147483648);
            assert.equal(narrowExports.native_u(-1), -1);
            const wideExports = new WebAssembly.Instance(new WebAssembly.Module(Buffer.from(nativeLibrary64, 'base64')),
                {env:{memory:new WebAssembly.Memory({address:'i64', initial:1n})}}).exports;
            wideExports.start();
            assert.equal(wideExports.native_i(-0x180000000n), -0x180000000n);
            assert.equal(wideExports.native_u(0x180000000n), 0x180000000n);
            """);
        using var node = Process.Start(start)!;
        JsonSerializer.Serialize(node.StandardInput.BaseStream, new { linked, linkedValue, Bits, Wide, limits, cases, wide, exact, shortRegion, wideSort, rewind, loopValue, native64, nativeLibrary32, nativeLibrary64, wideArrays, leavePlans, widePrograms, divisionRegion });
        node.StandardInput.Close();
        if (!node.WaitForExit(10000))
        {
            node.Kill();
            throw new TimeoutException("Resident WASM did not terminate");
        }
        if (node.ExitCode != 0) throw new Exception("Resident WASM execution failed");
        Console.WriteLine($"PASS: resident three-assembly calls = {linkedValue}, overloads, reference order, identity, ambiguity and cyclic scope checks.");
        Console.WriteLine($"PASS: {Bits.Length + Wide.Length} resident export comparisons each on executable and library.");
        Console.WriteLine($"PASS: resident WASM {cases.Count(c => c.Status == 0)} wasm32 modules, {limits.Length} exact-fit/short lifetime pairs, {limits.Length + 2 + native64.Length + wideArrays.Length + widePrograms.Length} wasm64 fixtures, Main = {cases[0].Expected}, Radix = {cases[1].Expected}.");
    }
}
