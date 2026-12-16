using System.Reflection.PortableExecutable;

namespace Il2Native.Compiler;

internal static class Wasm
{
    internal static byte[] Emit(FrozenProgram program)
    {
        var indices = new Dictionary<Definition, int>();
        foreach (var body in program.Bodies) indices.Add(body.Id, indices.Count);
        var module = new Bytes { 0, 97, 115, 109, 1, 0, 0, 0 };
        var arities = program.Bodies.Select(body => body.Arity).Distinct().Order().ToArray();
        var types = new Bytes();
        types.Number(arities.Length);
        foreach (int arity in arities)
        {
            types.Add(0x60);
            types.Number(arity);
            for (int i = 0; i < arity; i++) types.Add(0x7f);
            types.Add(1);
            types.Add(0x7f);
        }
        module.Section(1, types);
        var functions = new Bytes();
        functions.Number(indices.Count);
        var code = new Bytes();
        code.Number(indices.Count);
        foreach (var body in program.Bodies)
        {
            functions.Number(Array.BinarySearch(arities, body.Arity));
            var bytes = new Bytes { 1 };
            bool dispatch = body.Blocks.Length > 1 || body.Blocks[0].Taken >= 0;
            int pc = body.Arity + body.Operations.Length;
            bytes.Number(body.Operations.Length + (dispatch ? 1 : 0));
            bytes.Add(0x7f);
            void Load(int value)
            {
                bytes.Add(0x20);
                bytes.Number(body.Arity + value);
            }
            // Parameters of block zero start as the arguments followed by zero-initialized locals.
            for (int i = 0; i < body.Arity; i++)
            {
                bytes.Add(0x20);
                bytes.Number(i);
                bytes.Add(0x21);
                bytes.Number(body.Arity + i);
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
                if (dispatch) bytes.Add(0x0b);
                for (int i = block.First + block.Parameters; i < block.End; i++)
                {
                    var op = body.Operations[i];
                    switch (op.Kind)
                    {
                        case Op.Constant:
                            bytes.Add(0x41);
                            bytes.Number(op.Constant, signed: true);
                            break;
                        case Op.Call:
                            foreach (int operand in body.Operands.AsSpan(op.Left, op.Right)) Load(operand);
                            bytes.Add(0x10);
                            bytes.Number(indices[op.Callee]);
                            break;
                        default:
                            Load(op.Left);
                            Load(op.Right);
                            bytes.Add(op.Kind switch
                            {
                                Op.Equal => 0x46, Op.NotEqual => 0x47, Op.Less => 0x48, Op.LessUnsigned => 0x49,
                                Op.Greater => 0x4a, Op.GreaterUnsigned => 0x4b, Op.AtMost => 0x4c,
                                Op.AtMostUnsigned => 0x4d, Op.AtLeast => 0x4e, Op.AtLeastUnsigned => 0x4f,
                                Op.Add => 0x6a, Op.Subtract => 0x6b, Op.Multiply => 0x6c,
                                _ => throw new InvalidOperationException()
                            });
                            break;
                    }
                    bytes.Add(0x21);
                    bytes.Number(body.Arity + i);
                }
                void Jump(int target)
                {
                    var dest = body.Blocks[target];
                    // Load every source before writing any destination, including on a self-edge.
                    foreach (int value in body.Operands.AsSpan(block.Frame, dest.Parameters)) Load(value);
                    for (int j = dest.Parameters - 1; j >= 0; j--)
                    {
                        bytes.Add(0x21);
                        bytes.Number(body.Arity + dest.First + j);
                    }
                    bytes.Add(0x41);
                    bytes.Number(target, signed: true);
                    bytes.Add(0x21);
                    bytes.Number(pc);
                }
                if (block.Taken < 0)
                {
                    Load(block.Value);
                    bytes.Add(0x0f);
                    continue;
                }
                if (block.Other >= 0)
                {
                    Load(block.Value);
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
        var exports = new Bytes { 1, 4, 109, 97, 105, 110, 0 };
        exports.Number(indices[program.Entry]);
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

        internal void Number(int value, bool signed = false)
        {
            while (true)
            {
                int bits = value & 127;
                value >>= 7;
                int end = signed && (bits & 64) != 0 ? -1 : 0;
                if (value == end) { Add((byte)bits); return; }
                Add((byte)(bits | 128));
            }
        }
    }
}

/// <summary>Scalar subset for a single module with a parameterless int32 entry point.</summary>
public static class Compilation
{
    public static byte[] CompileWasm(Stream assembly)
    {
        using var pe = new PEReader(assembly, PEStreamOptions.LeaveOpen);
        return Wasm.Emit(Import.Read(pe));
    }
}
