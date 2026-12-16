namespace Il2Native.Compiler;

internal static class Wasm
{
    internal static byte[] Emit(EmissionPlan plan)
    {
        var indices = new Dictionary<Definition, int>();
        var module = new Bytes { 0, 97, 115, 109, 1, 0, 0, 0 };
        static byte Encoding(Scalar type) => type.StackType() switch
        {
            Scalar.I32 => 0x7f, Scalar.I64 => 0x7e, _ => throw new InvalidOperationException()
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
        var types = new Bytes();
        types.Number(signatures.Count);
        types.AddRange(records);
        module.Section(1, types);
        var globals = new Dictionary<FieldId, int>();
        var storage = new Bytes();
        int initializerCount = plan.Jobs.Count(job => job.Body.IsInitializer);
        storage.Number(plan.Statics.Length + initializerCount);
        foreach (var (field, initialValue) in plan.Statics)
        {
            globals.Add(field.Id, globals.Count);
            storage.Add(Encoding(field.Type));
            storage.Add(1);
            storage.Add(field.Type.StackType() == Scalar.I64 ? (byte)0x42 : (byte)0x41);
            storage.Number(initialValue, signed: true);
            storage.Add(0x0b);
        }
        for (int i = 0; i < initializerCount; i++)
            storage.AddRange([0x7f, 1, 0x41, 0, 0x0b]);
        int nextGuard = plan.Statics.Length;
        var functions = new Bytes();
        functions.Number(indices.Count);
        var code = new Bytes();
        code.Number(indices.Count);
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
            int narrow = 0, wide = 0;
            foreach (var block in body.Blocks)
            {
                int n = 0, w = 0;
                for (int i = block.First; i < block.End; i++)
                {
                    if (i - block.First < fixedCount) local[i] = i - block.First;
                    else if (!demanded[i]) continue;
                    else if (body.Operations[i].Type == Scalar.I64) local[i] = ~w++;
                    else if (body.Operations[i].Type == Scalar.I32) local[i] = fixedCount + n++;
                }
                narrow = Math.Max(narrow, n);
                wide = Math.Max(wide, w);
            }
            int pc = fixedCount + narrow;
            if (dispatch) narrow++;
            for (int i = 0; i < local.Length; i++)
                if (local[i] < 0) local[i] = fixedCount + narrow + ~local[i];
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
            Declare(Scalar.I32, narrow);
            Declare(Scalar.I64, wide);
            bytes.Number(groups.Count);
            foreach (var group in groups)
            {
                bytes.Number(group.Count);
                bytes.Add(group.Type);
            }
            if (body.IsInitializer)
            {
                // Single-threaded, nonthrowing subset. Recursive access observes the
                // partially initialized values instead of invoking the body again.
                int guard = nextGuard++;
                bytes.Add(0x23);
                bytes.Number(guard);
                bytes.AddRange([0x04, 0x40, 0x0f, 0x0b, 0x41, 1, 0x24]);
                bytes.Number(guard);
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
                if (dispatch) bytes.Add(0x0b);
                for (int i = block.First + block.Parameters; i < block.End; i++)
                {
                    if (!demanded[i]) continue;
                    var op = body.Operations[i];
                    switch (op.Kind)
                    {
                        case Op.Constant:
                            bytes.Add(op.Type == Scalar.I64 ? (byte)0x42 : (byte)0x41);
                            bytes.Number(op.Constant, signed: true);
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
                        case Op.Wrap or Op.Extend or Op.ExtendUnsigned:
                            Load(op.Left);
                            bytes.Add(op.Kind switch { Op.Wrap => 0xa7, Op.Extend => 0xac, _ => 0xad });
                            break;
                        case Op.LoadStatic:
                            bytes.Add(0x23);
                            bytes.Number(globals[op.Field.Id]);
                            break;
                        case Op.StoreStatic:
                            Load(op.Left);
                            bytes.Add(0x24);
                            bytes.Number(globals[op.Field.Id]);
                            break;
                        case Op.Call:
                            foreach (int operand in body.Operands.AsSpan(op.Left, op.Right)) Load(operand);
                            bytes.Add(0x10);
                            bytes.Number(indices[op.Callee]);
                            break;
                        default:
                            Load(op.Left);
                            Load(op.Right);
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
                    if (block.Value >= 0) Load(block.Value);
                    bytes.Add(0x0f);
                    continue;
                }
                if (block.CaseCount > 0)
                {
                    // Duplicate labels share one edge assignment. Depth zero exits the innermost block.
                    var cases = body.Operands.AsSpan(block.Frame - block.CaseCount, block.CaseCount);
                    var depths = new Dictionary<int, int> { [block.Taken] = 0 };
                    foreach (int target in cases) depths.TryAdd(target, depths.Count);
                    for (int j = 0; j < depths.Count; j++) bytes.AddRange([0x02, 0x40]);
                    Load(block.Value);
                    bytes.Add(0x0e);
                    bytes.Number(cases.Length);
                    foreach (int target in cases) bytes.Number(depths[target]);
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
            bytes.Add(0x0b);
            code.Payload(bytes);
        }
        module.Section(3, functions);
        if (globals.Count + initializerCount > 0) module.Section(6, storage);
        var exports = new Bytes();
        exports.Number(plan.Exports.Length);
        foreach (var export in plan.Exports)
        {
            var name = System.Text.Encoding.UTF8.GetBytes(export.Name);
            exports.Number(name.Length);
            exports.AddRange(name);
            exports.Add(0);
            exports.Number(indices[export.Method]);
        }
        module.Section(7, exports);
        module.Section(10, code);
        return module.ToArray();
    }

    private sealed class Bytes : List<byte>
    {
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

/// <summary>Compile a root assembly with its explicitly supplied IL dependencies. Streams remain open.</summary>
public static class Compilation
{
    public static byte[] CompileWasm(Stream assembly, params Stream[] references)
    {
        using var modules = new AssemblySet(assembly, references);
        var program = Import.Read(modules);
        var solution = Solution.Solve(program);
        return Wasm.Emit(EmissionPlan.Create(solution));
    }
}
