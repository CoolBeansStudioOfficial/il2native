using Il2Native.Compiler;

namespace Il2Native.Compiler.Tests.ScalarBaseline;

internal static class Wasm
{
    internal static byte[] Emit(EmissionPlan plan, WasmTarget target)
    {
        if (plan.Width != target.Width)
            throw new InvalidOperationException("Target address width differs from frozen layout");
        var indices = new Dictionary<Definition, int>();
        var sites = new List<FaultSite>();
        int imports = plan.Jobs.Any(job => job.MayThrow) ? 1 : 0;
        if (imports != 0 && target.Exceptions == FeaturePolicy.Forbidden)
            throw new NotSupportedException("Throwing methods require WASM exception handling for this lowering");
        bool memory64 = target.Width == AddressWidth.Bits64;
        var pointer = memory64 ? Scalar.I64 : Scalar.I32;
        static bool NeedsFrame(BodyJob job) => job.Body.Operations.Any(op => op.Kind == Op.StackAllocate);
        bool stack = plan.Jobs.Any(NeedsFrame);
        bool bulk = stack && target.BulkMemory != FeaturePolicy.Forbidden;
        long top = 0;
        if (stack)
        {
            if (target.StackBase <= 0 || target.StackBytes <= 0 || target.StackBase % 16 != 0 || target.StackBytes % 16 != 0
                || target.StackBase > long.MaxValue - target.StackBytes)
                throw new ArgumentException("Stack region must be positive and aligned to 16 bytes");
            top = target.StackBase + target.StackBytes;
            if ((!memory64 && top > uint.MaxValue) || ((top - 1) >> 16) >= target.InitialPages)
                throw new ArgumentException("Stack region exceeds initial memory or address width");
        }
        var wrapped = new Dictionary<Definition, int>();
        var module = new Bytes { 0, 97, 115, 109, 1, 0, 0, 0 };
        static byte Encoding(Scalar type) => type.StackType() switch
        {
            Scalar.I32 => 0x7f, Scalar.I64 => 0x7e, Scalar.F32 => 0x7d, Scalar.F64 => 0x7c,
            _ => throw new InvalidOperationException()
        };
        var signatures = new Dictionary<string, int>(StringComparer.Ordinal);
        var signatureIds = new List<int>();
        var records = new Bytes();
        foreach (var job in plan.Jobs)
        {
            var method = job.Body;
            indices.Add(method.Id, indices.Count);
            var signature = method.Signature;
            var record = new Bytes { 0x60 };
            record.Number(signature.Parameters.Length);
            foreach (var parameter in signature.Parameters) record.Add(Encoding(parameter));
            if (signature.Result == Scalar.Void) record.Add(0);
            else
            {
                record.Add(1);
                record.Add(Encoding(signature.Result));
            }
            string key = Convert.ToHexString(record.ToArray());
            if (signatures.TryAdd(key, signatures.Count)) records.AddRange(record);
            signatureIds.Add(signatures[key]);
        }
        foreach (var export in plan.Exports)
            if (plan.Jobs[indices[export.Method]].MayThrow)
                wrapped.TryAdd(export.Method, imports + indices.Count + wrapped.Count);
        var types = new Bytes();
        types.Number(signatures.Count + imports);
        types.AddRange(records);
        if (imports != 0) types.AddRange([0x60, 1, 0x7f, 0]); // tag and report_exception(i32 site)
        module.Section(1, types);
        var host = new Bytes { (byte)(1 + imports) };
        host.Name("il2native");
        host.Name("memory");
        host.Add(2);
        host.Add((byte)((memory64 ? 4 : 0) | (target.MaximumPages.HasValue ? 1 : 0)));
        host.Number(target.InitialPages);
        if (target.MaximumPages is long max) host.Number(max);
        if (imports != 0)
        {
            host.Name("il2native");
            host.Name("report_exception");
            host.Add(0);
            host.Number(signatures.Count);
        }
        module.Section(2, host);
        var globals = new Dictionary<FieldId, int>();
        var storage = new Bytes();
        int initializerCount = plan.Jobs.Count(job => job.Body.IsInitializer);
        int sp = plan.Statics.Length + initializerCount;
        storage.Number(sp + (stack ? 1 : 0));
        foreach (var (field, initialValue) in plan.Statics)
        {
            globals.Add(field.Id, globals.Count);
            storage.Add(Encoding(field.Type));
            storage.Add(1);
            storage.Constant(field.Type.StackType(), initialValue);
            storage.Add(0x0b);
        }
        for (int i = 0; i < initializerCount; i++)
            storage.AddRange([0x7f, 1, 0x41, 0, 0x0b]);
        if (stack)
        {
            storage.Add(Encoding(pointer));
            storage.Add(1);
            storage.Constant(pointer, memory64 ? top : unchecked((int)top));
            storage.Add(0x0b);
        }
        int nextGuard = plan.Statics.Length;
        var functions = new Bytes();
        functions.Number(indices.Count + wrapped.Count);
        var code = new Bytes();
        code.Number(indices.Count + wrapped.Count);
        foreach (var job in plan.Jobs)
        {
            var body = job.Body;
            functions.Number(signatureIds[indices[body.Id]]);
            var bytes = new Bytes();
            bool dispatch = body.Blocks.Length > 1 || body.Blocks[0].Taken >= 0;
            var demanded = job.Live;
            // Arguments and IL locals have fixed slots. Reuse remaining locals by stack type
            // across blocks, with simultaneous assignments on every control-flow edge.
            int arity = body.Signature.Parameters.Length;
            int fixedCount = body.Blocks[0].Parameters;
            var local = new int[body.Operations.Length];
            Scalar[] kinds = [Scalar.I32, Scalar.I64, Scalar.F32, Scalar.F64];
            int Bucket(Scalar type) => 0x7f - Encoding(type);
            var counts = new int[kinds.Length];
            var peak = new int[kinds.Length];
            foreach (var block in body.Blocks)
            {
                Array.Clear(counts);
                for (int i = block.First; i < block.End; i++)
                {
                    if (i - block.First < fixedCount) local[i] = i - block.First;
                    else if (demanded[i] && body.Operations[i].Type != Scalar.Void)
                        local[i] = counts[Bucket(body.Operations[i].Type)]++;
                }
                for (int k = 0; k < kinds.Length; k++) peak[k] = Math.Max(peak[k], counts[k]);
            }
            int pc = fixedCount + peak[0];
            if (dispatch) peak[0]++;
            var bases = new int[kinds.Length];
            bases[0] = fixedCount;
            for (int k = 1; k < kinds.Length; k++) bases[k] = bases[k - 1] + peak[k - 1];
            foreach (var block in body.Blocks)
                for (int i = block.First + fixedCount; i < block.End; i++)
                    if (demanded[i] && body.Operations[i].Type != Scalar.Void)
                        local[i] += bases[Bucket(body.Operations[i].Type)];
            var groups = new List<(byte Type, int Count)>();
            void Declare(Scalar type, int count)
            {
                if (count == 0) return;
                byte encoding = Encoding(type);
                if (groups.Count > 0 && groups[^1].Type == encoding)
                    groups[^1] = (encoding, groups[^1].Count + count);
                else groups.Add((encoding, count));
            }
            for (int i = arity; i < fixedCount; i++) Declare(body.Operations[i].Type, 1);
            for (int k = 0; k < kinds.Length; k++) Declare(kinds[k], peak[k]);
            bool frame = NeedsFrame(job);
            int saved = fixedCount + peak.Sum();
            if (frame) Declare(pointer, 1);
            bytes.Number(groups.Count);
            foreach (var group in groups)
            {
                bytes.Number(group.Count);
                bytes.Add(group.Type);
            }
            if (body.IsInitializer)
            {
                if (job.MayThrow)
                    throw new NotSupportedException("Throwing initializer requires cached TypeInitializationException");
                // Single-threaded, nonthrowing subset. Recursive access observes the
                // partially initialized values instead of invoking the body again.
                int guard = nextGuard++;
                bytes.Add(0x23);
                bytes.Number(guard);
                bytes.AddRange([0x04, 0x40, 0x0f, 0x0b, 0x41, 1, 0x24]);
                bytes.Number(guard);
            }
            void RestoreFrame()
            {
                bytes.Add(0x20);
                bytes.Number(saved);
                bytes.Add(0x24);
                bytes.Number(sp);
            }
            if (frame)
            {
                bytes.Add(0x23);
                bytes.Number(sp);
                bytes.Add(0x21);
                bytes.Number(saved);
                // Catch the managed fault payload, restore the caller's stack and propagate it.
                if (job.MayThrow) bytes.AddRange([0x02, 0x7f, 0x1f, 0x40, 1, 0, 0, 0]);
            }
            if (dispatch)
            {
                bytes.AddRange([0x03, 0x40]); // loop
                foreach (var _ in body.Blocks) bytes.AddRange([0x02, 0x40]);
                bytes.Add(0x20);
                bytes.Number(pc);
                bytes.Add(0x0e);
                bytes.Number(body.Blocks.Length);
                for (int i = 0; i < body.Blocks.Length; i++) bytes.Number(i);
                bytes.Number(0);
            }
            for (int b = 0; b < body.Blocks.Length; b++)
            {
                var block = body.Blocks[b];
                int Local(int value) => local[job.Source(value)];
                void Load(int value)
                {
                    bytes.Add(0x20);
                    bytes.Number(Local(value));
                }
                void Observable(int value)
                {
                    Load(value);
                    var type = body.Operations[value].Type;
                    if (!type.IsFloat()) return;
                    // select(x, canonicalNaN, x == x) preserves both zero signs.
                    bytes.Constant(type, type == Scalar.F32 ? 0x7fc00000 : 0x7ff8000000000000L);
                    Load(value);
                    Load(value);
                    bytes.Add(type == Scalar.F32 ? (byte)0x5b : (byte)0x61);
                    bytes.Add(0x1b);
                }
                if (dispatch) bytes.Add(0x0b);
                for (int i = block.First + block.Parameters; i < block.End; i++)
                {
                    if (!demanded[i]) continue;
                    var op = body.Operations[i];
                    switch (op.Kind)
                    {
                        case Op.Constant:
                            bytes.Constant(op.Type, op.Constant);
                            break;
                        case Op.CheckedConvert or Op.CheckedConvertUnsignedSource:
                            bytes.CheckedConversion(op, Local(op.Left), body.Operations[op.Left].Type, body.Id, sites);
                            break;
                        case Op.TruncateSigned or Op.TruncateUnsigned or Op.TruncateI8 or Op.TruncateU8
                            or Op.TruncateI16 or Op.TruncateU16:
                            bytes.Truncate(Local(op.Left), body.Operations[op.Left].Type, op.Type, op.Kind);
                            break;
                        case Op.FloatConvert or Op.FloatConvertUnsigned:
                            Load(op.Left);
                            int conversion = body.Operations[op.Left].Type switch
                            {
                                Scalar.F32 => 0xbb, Scalar.F64 => 0xb6,
                                Scalar.I32 => op.Type == Scalar.F32 ? 0xb2 : 0xb7,
                                Scalar.I64 => op.Type == Scalar.F32 ? 0xb4 : 0xb9,
                                _ => throw new InvalidOperationException()
                            };
                            bytes.Add((byte)(conversion + (op.Kind == Op.FloatConvertUnsigned ? 1 : 0)));
                            break;
                        case Op.Negate when op.Type.IsFloat():
                            Load(op.Left);
                            bytes.Add(op.Type == Scalar.F32 ? (byte)0x8c : (byte)0x9a);
                            break;
                        case Op.SignedByte or Op.UnsignedByte or Op.SignedShort or Op.UnsignedShort:
                            Load(op.Left);
                            if (body.Operations[op.Left].Type == Scalar.I64) bytes.Add(0xa7);
                            // Keep the baseline independent of the optional sign-extension feature.
                            if (op.Kind is Op.SignedByte or Op.SignedShort)
                            {
                                byte distance = op.Kind == Op.SignedByte ? (byte)24 : (byte)16;
                                bytes.AddRange([0x41, distance, 0x74, 0x41, distance, 0x75]);
                            }
                            else
                            {
                                bytes.Add(0x41);
                                bytes.Number(op.Kind == Op.UnsignedByte ? 255 : 65535, signed: true);
                                bytes.Add(0x71);
                            }
                            break;
                        case Op.Negate or Op.Complement:
                            bytes.Add(op.Type == Scalar.I64 ? (byte)0x42 : (byte)0x41);
                            bytes.Number(op.Kind == Op.Negate ? 0 : -1, signed: true);
                            Load(op.Left);
                            int unary = op.Kind == Op.Negate ? 0x6b : 0x73;
                            bytes.Add((byte)(unary + (op.Type == Scalar.I64 ? 0x12 : 0)));
                            break;
                        case Op.Copy:
                            Load(op.Left);
                            break;
                        case Op.Wrap or Op.Extend or Op.ExtendUnsigned:
                            Load(op.Left);
                            bytes.Add(op.Kind switch { Op.Wrap => 0xa7, Op.Extend => 0xac, _ => 0xad });
                            break;
                        case Op.StackAllocate:
                            bytes.Allocate(pointer, sp, Local(op.Left), Local(i), target.StackBase, bulk);
                            break;
                        case Op.LoadIndirect or Op.StoreIndirect:
                            bytes.CheckAddress(op, Local(op.Left), memory64, body.Id, sites);
                            Load(op.Left);
                            if (op.Kind == Op.StoreIndirect) Observable(op.Right);
                            bytes.Indirect(op);
                            break;
                        case Op.LoadStatic:
                            bytes.Add(0x23);
                            bytes.Number(globals[op.Field.Id]);
                            break;
                        case Op.StoreStatic:
                            Observable(op.Left);
                            bytes.Add(0x24);
                            bytes.Number(globals[op.Field.Id]);
                            break;
                        case Op.Call:
                            foreach (int operand in body.Operands.AsSpan(op.Left, op.Right)) Load(operand);
                            bytes.Add(0x10);
                            bytes.Number(imports + indices[op.Callee]);
                            break;
                        case Op.Divide or Op.DivideUnsigned or Op.Remainder or Op.RemainderUnsigned
                            or Op.CheckedAdd or Op.CheckedAddUnsigned or Op.CheckedMultiply or Op.CheckedMultiplyUnsigned
                            or Op.CheckedSubtract or Op.CheckedSubtractUnsigned:
                            bytes.CheckedInteger(op, Local(op.Left), Local(op.Right), body.Id, sites);
                            break;
                        default:
                            Load(op.Left);
                            Load(op.Right);
                            if (body.Operations[op.Left].Type.IsFloat())
                            {
                                bytes.FloatBinary(op.Kind, body.Operations[op.Left].Type);
                                break;
                            }
                            // IL shift counts are i32 even when the shifted operand is i64.
                            if (op.Type == Scalar.I64 && op.Kind is Op.ShiftLeft or Op.ShiftRight or Op.ShiftRightUnsigned)
                                bytes.Add(0xad);
                            int opcode = op.Kind switch
                            {
                                Op.Equal => 0x46, Op.NotEqual => 0x47, Op.Less => 0x48, Op.LessUnsigned => 0x49,
                                Op.Greater => 0x4a, Op.GreaterUnsigned => 0x4b, Op.AtMost => 0x4c,
                                Op.AtMostUnsigned => 0x4d, Op.AtLeast => 0x4e, Op.AtLeastUnsigned => 0x4f,
                                Op.Add => 0x6a, Op.Subtract => 0x6b, Op.Multiply => 0x6c,
                                Op.And => 0x71, Op.Or => 0x72, Op.Xor => 0x73,
                                Op.ShiftLeft => 0x74, Op.ShiftRight => 0x75, Op.ShiftRightUnsigned => 0x76,
                                _ => throw new InvalidOperationException()
                            };
                            if (body.Operations[op.Left].Type == Scalar.I64)
                                opcode += opcode >= 0x6a ? 0x12 : 0x0b;
                            bytes.Add((byte)opcode);
                            break;
                    }
                    if (op.Type == Scalar.Void) continue;
                    bytes.Add(0x21);
                    bytes.Number(Local(i));
                }
                void Jump(int target)
                {
                    var dest = body.Blocks[target];
                    // Load every source before writing any destination, including on a self-edge.
                    bool Copy(int slot) => demanded[dest.First + slot] && Local(body.Operands[block.Frame + slot]) != Local(dest.First + slot);
                    for (int j = 0; j < dest.Parameters; j++)
                        if (Copy(j)) Load(body.Operands[block.Frame + j]);
                    for (int j = dest.Parameters - 1; j >= 0; j--)
                    {
                        if (!Copy(j)) continue;
                        bytes.Add(0x21);
                        bytes.Number(Local(dest.First + j));
                    }
                    bytes.Add(0x41);
                    bytes.Number(target, signed: true);
                    bytes.Add(0x21);
                    bytes.Number(pc);
                }
                if (block.Taken < 0)
                {
                    if (frame) RestoreFrame();
                    if (block.Value >= 0) Observable(block.Value);
                    bytes.Add(0x0f);
                    continue;
                }
                if (block.CaseCount > 0)
                {
                    // Duplicate labels share one edge assignment. Depth zero exits the innermost block.
                    var cases = body.Operands.AsSpan(block.Frame - block.CaseCount, block.CaseCount);
                    var depths = new Dictionary<int, int> { [block.Taken] = 0 };
                    foreach (int label in cases) depths.TryAdd(label, depths.Count);
                    for (int j = 0; j < depths.Count; j++) bytes.AddRange([0x02, 0x40]);
                    Load(block.Value);
                    bytes.Add(0x0e);
                    bytes.Number(cases.Length);
                    foreach (int label in cases) bytes.Number(depths[label]);
                    bytes.Number(0);
                    foreach (var edge in depths.OrderBy(pair => pair.Value))
                    {
                        bytes.Add(0x0b);
                        Jump(edge.Key);
                        bytes.Add(0x0c);
                        bytes.Number(depths.Count - edge.Value - 1 + body.Blocks.Length - b - 1);
                    }
                    continue;
                }
                if (block.Other >= 0)
                {
                    Load(block.Value);
                    if (body.Operations[block.Value].Type == Scalar.I64) bytes.AddRange([0x50, 0x45]);
                    bytes.AddRange([0x04, 0x40]);
                    Jump(block.Taken);
                    bytes.Add(0x05);
                    Jump(block.Other);
                    bytes.Add(0x0b);
                }
                else Jump(block.Taken);
                bytes.Add(0x0c);
                bytes.Number(body.Blocks.Length - b - 1);
            }
            if (dispatch) bytes.AddRange([0x0b, 0x00]);
            if (frame && job.MayThrow)
            {
                bytes.AddRange([0x0b, 0x00, 0x0b]);
                RestoreFrame();
                bytes.AddRange([0x08, 0]);
            }
            bytes.Add(0x0b);
            code.Payload(bytes);
        }
        foreach (var wrapper in wrapped.OrderBy(entry => entry.Value))
        {
            int method = indices[wrapper.Key];
            var signature = plan.Jobs[method].Body.Signature;
            functions.Number(signatureIds[method]);
            // A matching catch branches to the outer block with the site ID. A
            // normal return bypasses the host entirely, including for void exports.
            var bytes = new Bytes { 0, 0x02, 0x7f, 0x1f, 0x40, 1, 0, 0, 0 };
            for (int i = 0; i < signature.Parameters.Length; i++)
            {
                bytes.Add(0x20);
                bytes.Number(i);
            }
            bytes.Add(0x10);
            bytes.Number(imports + method);
            bytes.AddRange([0x0f, 0x0b, 0x00, 0x0b, 0x10, 0]);
            if (signature.Result != Scalar.Void) bytes.Constant(signature.Result.StackType(), 0);
            bytes.Add(0x0b);
            code.Payload(bytes);
        }
        module.Section(3, functions);
        if (imports != 0)
        {
            var tags = new Bytes { 1, 0 };
            tags.Number(signatures.Count);
            module.Section(13, tags);
        }
        if (sp > 0 || stack) module.Section(6, storage);
        var exports = new Bytes();
        exports.Number(plan.Exports.Length);
        foreach (var export in plan.Exports)
        {
            exports.Name(export.Name);
            exports.Add(0);
            exports.Number(wrapped.GetValueOrDefault(export.Method, imports + indices[export.Method]));
        }
        module.Section(7, exports);
        module.Section(10, code);
        var contract = new Bytes();
        contract.Name("il2native.target");
        contract.AddRange(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            abi = "il2native-core", addressBits = (int)target.Width,
            initialPages = target.InitialPages, maximumPages = target.MaximumPages,
            stackBase = stack ? target.StackBase : 0, stackBytes = stack ? target.StackBytes : 0,
            required = new { memory64 = memory64 || target.Memory64 == FeaturePolicy.Required,
                bulkMemory = bulk || target.BulkMemory == FeaturePolicy.Required,
                exceptions = imports != 0 || target.Exceptions == FeaturePolicy.Required },
            used = new { memory64, bulkMemory = bulk, exceptions = imports != 0 }
        }));
        module.Section(0, contract);
        if (sites.Count > 0)
        {
            var table = new Bytes();
            table.Name("il2native.exceptions");
            table.AddRange(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(sites));
            module.Section(0, table);
        }
        return module.ToArray();
    }

    private readonly record struct FaultSite(string Type, string Message, int Module, int Method, int Offset);

    private sealed class Bytes : List<byte>
    {
        internal void Name(string name)
        {
            var encoded = System.Text.Encoding.UTF8.GetBytes(name);
            Number(encoded.Length);
            AddRange(encoded);
        }

        private void ThrowIf(Definition method, int offset, List<FaultSite> sites,
            string type = "System.OverflowException", string message = "Arithmetic operation resulted in an overflow.")
        {
            AddRange([0x04, 0x40]);
            Constant(Scalar.I32, sites.Count);
            sites.Add(new(type, message, method.Module, method.Row, offset));
            AddRange([0x08, 0, 0x0b]);
        }

        internal void Allocate(Scalar type, int sp, int size, int cursor, long bottom, bool bulk)
        {
            bool wide = type == Scalar.I64;
            void Get(int slot) { Add(0x20); Number(slot); }
            void StackPointer() { Add(0x23); Number(sp); }
            Get(size);
            Add(wide ? (byte)0x50 : (byte)0x45);
            AddRange([0x04, wide ? (byte)0x7e : (byte)0x7f]);
            Constant(type, 0);
            Add(0x05);
            // Compare before subtraction. The aligned lower bound also covers padding.
            Get(size);
            StackPointer();
            Constant(type, wide ? bottom : unchecked((int)bottom));
            Add(wide ? (byte)0x7d : (byte)0x6b);
            Add(wide ? (byte)0x56 : (byte)0x4b);
            AddRange([0x04, 0x40, 0x00, 0x0b]); // fatal stack exhaustion
            StackPointer();
            Get(size);
            Add(wide ? (byte)0x7d : (byte)0x6b);
            Constant(type, -16);
            Add(wide ? (byte)0x83 : (byte)0x71);
            Add(0x24);
            Number(sp);
            StackPointer();
            if (bulk)
            {
                Constant(Scalar.I32, 0);
                Get(size);
                AddRange([0xfc, 11, 0]); // memory.fill
            }
            else
            {
                Add(0x21);
                Number(cursor);
                AddRange([0x03, 0x40]);
                Get(cursor);
                Constant(Scalar.I32, 0);
                AddRange([0x3a, 0, 0]);
                Get(cursor);
                Constant(type, 1);
                Add(wide ? (byte)0x7c : (byte)0x6a);
                Add(0x22);
                Number(cursor);
                StackPointer();
                Get(size);
                Add(wide ? (byte)0x7c : (byte)0x6a);
                Add(wide ? (byte)0x54 : (byte)0x49);
                AddRange([0x0d, 0, 0x0b]);
            }
            StackPointer();
            Add(0x0b);
        }

        internal void CheckAddress(Operation op, int address, bool wide, Definition method, List<FaultSite> sites)
        {
            var type = wide ? Scalar.I64 : Scalar.I32;
            int last = op.StorageType.ByteSize() - 1;
            void Get()
            {
                Add(0x20);
                Number(address);
            }
            Get();
            Add(wide ? (byte)0x50 : (byte)0x45);
            ThrowIf(method, op.Offset, sites, "System.NullReferenceException",
                "Object reference not set to an instance of an object.");
            // Compare page indices so a full address space never overflows a byte count.
            if (last != 0)
            {
                Get();
                Constant(type, -1 - last);
                Add(wide ? (byte)0x56 : (byte)0x4b); // address > unsignedMax - last
            }
            Get();
            if (last != 0)
            {
                Constant(type, last);
                Add(wide ? (byte)0x7c : (byte)0x6a);
            }
            Constant(type, 16);
            Add(wide ? (byte)0x88 : (byte)0x76);
            AddRange([0x3f, 0]); // memory.size
            Add(wide ? (byte)0x5a : (byte)0x4f); // ge_u
            if (last != 0) Add(0x72);
            ThrowIf(method, op.Offset, sites, "System.AccessViolationException",
                "Attempted to read or write protected memory.");
        }

        internal void Indirect(Operation op)
        {
            bool store = op.Kind == Op.StoreIndirect;
            int opcode = op.StorageType switch
            {
                Scalar.I8 => store ? 0x3a : 0x2c, Scalar.U8 => store ? 0x3a : 0x2d,
                Scalar.I16 => store ? 0x3b : 0x2e, Scalar.U16 => store ? 0x3b : 0x2f,
                Scalar.I32 or Scalar.U32 => store ? 0x36 : 0x28,
                Scalar.I64 or Scalar.U64 => store ? 0x37 : 0x29,
                Scalar.F32 => store ? 0x38 : 0x2a, Scalar.F64 => store ? 0x39 : 0x2b,
                _ => throw new InvalidOperationException()
            };
            AddRange([(byte)opcode, 0, 0]); // arbitrary byte alignment, no displacement
        }

        internal void CheckedConversion(Operation op, int source, Scalar input, Definition method, List<FaultSite> sites)
        {
            bool unsigned = op.StorageType is Scalar.U8 or Scalar.U16 or Scalar.U32 or Scalar.U64;
            int width = op.StorageType switch
            {
                Scalar.I8 or Scalar.U8 => 8, Scalar.I16 or Scalar.U16 => 16,
                Scalar.I32 or Scalar.U32 => 32, _ => 64
            };
            int magnitude = width - (unsigned ? 0 : 1);
            void Get()
            {
                Add(0x20);
                Number(source);
            }
            if (input.IsFloat())
            {
                bool single = input == Scalar.F32;
                double limit = Math.ScaleB(1, magnitude);
                void InRange(double bound, Op comparison)
                {
                    Get();
                    // Range applies after truncation toward zero, including (-1, 0) for unsigned.
                    Add(single ? (byte)0x8f : (byte)0x9d);
                    Constant(input, single ? BitConverter.SingleToInt32Bits((float)bound)
                        : BitConverter.DoubleToInt64Bits(bound));
                    FloatBinary(comparison, input);
                }
                InRange(unsigned ? 0 : -limit, Op.AtLeast);
                InRange(limit, Op.Less);
                AddRange([0x71, 0x45]); // !(lower <= trunc(x) < upper), also rejects NaN
                ThrowIf(method, op.Offset, sites);
                Get();
                Add((byte)((width == 64 ? 0xae : 0xa8) + (single ? 0 : 2) + (unsigned ? 1 : 0)));
                return;
            }

            bool unsignedSource = op.Kind == Op.CheckedConvertUnsignedSource;
            void Extended()
            {
                Get();
                if (input == Scalar.I32) Add(unsignedSource ? (byte)0xad : (byte)0xac);
            }
            if (!unsignedSource)
            {
                Extended();
                Constant(Scalar.I64, unsigned ? 0 : unchecked(-(1L << magnitude)));
                Add(0x53); // i64.lt_s
            }
            Extended();
            Constant(Scalar.I64, magnitude == 64 ? -1 : unchecked((1L << magnitude) - 1));
            Add(unsignedSource || unsigned ? (byte)0x56 : (byte)0x55); // gt_u or gt_s
            if (!unsignedSource) Add(0x72);
            ThrowIf(method, op.Offset, sites);
            Extended();
            if (width < 64) Add(0xa7);
        }

        internal void CheckedInteger(Operation op, int left, int right, Definition method, List<FaultSite> sites)
        {
            bool wide = op.Type == Scalar.I64;
            void Get(int local)
            {
                Add(0x20);
                Number(local);
            }
            void OverflowIf() => ThrowIf(method, op.Offset, sites);
            void Binary(int opcode) => Add((byte)(opcode + (wide ? 0x12 : 0)));
            void Compare(int opcode) => Add((byte)(opcode + (wide ? 0x0b : 0)));
            void Compute(int opcode)
            {
                Get(left);
                Get(right);
                Binary(opcode);
            }
            void IsMinTimesNegativeOne()
            {
                Get(left);
                Constant(op.Type, wide ? long.MinValue : int.MinValue);
                Compare(0x46);
                Get(right);
                Constant(op.Type, -1);
                Compare(0x46);
                Add(0x71);
            }
            if (op.Kind is Op.CheckedAdd or Op.CheckedSubtract)
            {
                // Signed overflow changes the sign of x when x and y have
                // equal signs for addition, opposite signs for subtraction.
                bool add = op.Kind == Op.CheckedAdd;
                int arithmetic = add ? 0x6a : 0x6b;
                Compute(0x73); // x ^ y
                if (add)
                {
                    Constant(op.Type, -1);
                    Binary(0x73);
                }
                Get(left);
                Compute(arithmetic);
                Binary(0x73);
                Binary(0x71);
                Constant(op.Type, 0);
                Compare(0x48); // lt_s
                OverflowIf();
                Compute(arithmetic);
                return;
            }
            if (op.Kind is Op.CheckedAddUnsigned or Op.CheckedSubtractUnsigned)
            {
                bool add = op.Kind == Op.CheckedAddUnsigned;
                if (add) Compute(0x6a);
                else Get(left);
                Get(add ? left : right);
                Compare(0x49); // sum < x or x < y
                OverflowIf();
                Compute(add ? 0x6a : 0x6b);
                return;
            }
            if (op.Kind is Op.CheckedMultiply or Op.CheckedMultiplyUnsigned)
            {
                // Recover x from the wrapped product. Exclude both trapping
                // divisors before dividing, including when the product wrapped to MIN.
                bool signed = op.Kind == Op.CheckedMultiply;
                Get(right);
                Constant(op.Type, 0);
                Compare(0x47);
                if (signed)
                {
                    Get(right);
                    Constant(op.Type, -1);
                    Compare(0x47);
                    Add(0x71);
                }
                AddRange([0x04, 0x7f]); // if (result i32)
                Compute(0x6c);
                Get(right);
                Binary(signed ? 0x6d : 0x6e);
                Get(left);
                Compare(0x47);
                Add(0x05);
                if (signed) IsMinTimesNegativeOne();
                else Constant(Scalar.I32, 0);
                Add(0x0b);
                OverflowIf();
                Compute(0x6c);
                return;
            }
            Get(right);
            Add(wide ? (byte)0x50 : (byte)0x45);
            ThrowIf(method, op.Offset, sites, "System.DivideByZeroException", "Attempted to divide by zero.");
            if (op.Kind is Op.Divide or Op.Remainder)
            {
                // WASM rem_s would silently return zero on this pair, while the CLR throws.
                IsMinTimesNegativeOne();
                OverflowIf();
            }
            Get(left);
            Get(right);
            int opcode = op.Kind switch
            {
                Op.Divide => 0x6d, Op.DivideUnsigned => 0x6e,
                Op.Remainder => 0x6f, Op.RemainderUnsigned => 0x70,
                _ => throw new InvalidOperationException()
            };
            Add((byte)(opcode + (wide ? 0x12 : 0)));
        }

        // Keep trapping truncation inside the proven-safe branch. The upper bounds
        // are exclusive powers of two, exactly representable even at i64 precision.
        internal void Truncate(int source, Scalar input, Scalar output, Op kind)
        {
            bool wide = output == Scalar.I64;
            bool single = input == Scalar.F32;
            bool unsigned = kind is Op.TruncateUnsigned or Op.TruncateU8 or Op.TruncateU16;
            int width = kind switch
            {
                Op.TruncateI8 or Op.TruncateU8 => 8,
                Op.TruncateI16 or Op.TruncateU16 => 16,
                _ => wide ? 64 : 32
            };
            int magnitude = width - (unsigned ? 0 : 1);
            long min = unsigned ? 0 : unchecked(-(1L << magnitude));
            long max = magnitude == 64 ? -1 : unchecked((1L << magnitude) - 1);
            if (!wide) max = unchecked((int)max);
            double limit = Math.ScaleB(1, magnitude);
            void Get()
            {
                Add(0x20);
                Number(source);
            }
            void Bound(double value)
            {
                Constant(input, single ? BitConverter.SingleToInt32Bits((float)value)
                    : BitConverter.DoubleToInt64Bits(value));
            }
            void IfResult()
            {
                Add(0x04);
                Add(wide ? (byte)0x7e : (byte)0x7f);
            }
            Get();
            Get();
            FloatBinary(Op.NotEqual, input);
            IfResult();
            Constant(output, 0);
            Add(0x05);
            Get();
            Bound(unsigned ? 0 : -limit);
            FloatBinary(Op.AtMost, input);
            IfResult();
            Constant(output, min);
            Add(0x05);
            Get();
            Bound(limit);
            FloatBinary(Op.AtLeast, input);
            IfResult();
            Constant(output, max);
            Add(0x05);
            Get();
            Add((byte)((wide ? 0xae : 0xa8) + (single ? 0 : 2) + (unsigned ? 1 : 0)));
            AddRange([0x0b, 0x0b, 0x0b]);
        }

        internal void Constant(Scalar type, long bits)
        {
            if (!type.IsFloat())
            {
                Add(type == Scalar.I64 ? (byte)0x42 : (byte)0x41);
                Number(bits, signed: true);
                return;
            }
            bool single = type == Scalar.F32;
            Add(single ? (byte)0x43 : (byte)0x44);
            if (single && float.IsNaN(BitConverter.Int32BitsToSingle((int)bits))) bits = 0x7fc00000;
            if (!single && double.IsNaN(BitConverter.Int64BitsToDouble(bits))) bits = 0x7ff8000000000000L;
            for (int i = 0; i < (single ? 4 : 8); i++) Add((byte)(bits >> (8 * i)));
        }

        internal void FloatBinary(Op kind, Scalar type)
        {
            // For floats the IL .un predicates include unordered pairs. Invert the
            // complementary ordered comparison rather than swapping the operands.
            int code = kind switch
            {
                Op.Equal => 0x5b, Op.NotEqual => 0x5c,
                Op.Less or Op.AtLeastUnsigned => 0x5d, Op.Greater or Op.AtMostUnsigned => 0x5e,
                Op.AtMost or Op.GreaterUnsigned => 0x5f, Op.AtLeast or Op.LessUnsigned => 0x60,
                Op.Add => 0x92, Op.Subtract => 0x93, Op.Multiply => 0x94, Op.FloatDivide => 0x95,
                _ => throw new InvalidOperationException()
            };
            if (type == Scalar.F64) code += code < 0x92 ? 6 : 14;
            Add((byte)code);
            if (kind is Op.AtLeastUnsigned or Op.AtMostUnsigned or Op.GreaterUnsigned or Op.LessUnsigned)
                Add(0x45);
        }

        internal void Section(byte id, Bytes data)
        {
            Add(id);
            Payload(data);
        }

        internal void Payload(Bytes data)
        {
            Number(data.Count);
            AddRange(data);
        }

        internal void Number(long value, bool signed = false)
        {
            while (true)
            {
                int bits = (int)(value & 127);
                value >>= 7;
                int end = signed && (bits & 64) != 0 ? -1 : 0;
                if (value == end) { Add((byte)bits); return; }
                Add((byte)(bits | 128));
            }
        }
    }
}

/// <summary>Independent scalar baseline for tests only. Streams remain open.</summary>
internal static class BaselineCompilation
{
    public static byte[] CompileWasm(Stream assembly, params Stream[] references) =>
        CompileWasm(new WasmTarget(), assembly, references);

    public static byte[] CompileWasm(WasmTarget target, Stream assembly, params Stream[] references)
    {
        target.Validate();
        using var modules = new AssemblySet(assembly, references);
        var program = Import.Read(modules, target.Width);
        var solution = Solution.Solve(program);
        return Wasm.Emit(EmissionPlan.Create(solution), target);
    }
}
