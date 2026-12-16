using System.Reflection.PortableExecutable;

namespace Il2Native.Compiler;

internal static class Wasm
{
    internal static byte[] Emit(FrozenProgram program)
    {
        var indices = new Dictionary<Definition, int>();
        foreach (var body in program.Bodies) indices.Add(body.Id, indices.Count);
        var module = new Bytes { 0, 97, 115, 109, 1, 0, 0, 0 };
        module.Section(1, [1, 0x60, 0, 1, 0x7f]);
        var functions = new Bytes();
        functions.Number(indices.Count);
        var code = new Bytes();
        code.Number(indices.Count);
        foreach (var body in program.Bodies)
        {
            functions.Add(0);
            var bytes = new Bytes { 1 };
            bytes.Number(body.Operations.Length);
            bytes.Add(0x7f);
            void Load(int value)
            {
                bytes.Add(0x20);
                bytes.Number(value);
            }
            for (int i = 0; i < body.Operations.Length; i++)
            {
                var op = body.Operations[i];
                switch (op.Kind)
                {
                    case Op.Constant:
                        bytes.Add(0x41);
                        bytes.Number(op.Constant, signed: true);
                        break;
                    case Op.Call:
                        bytes.Add(0x10);
                        bytes.Number(indices[op.Callee]);
                        break;
                    default:
                        Load(op.Left);
                        Load(op.Right);
                        bytes.Add(op.Kind switch
                        {
                            Op.Add => 0x6a, Op.Subtract => 0x6b, Op.Multiply => 0x6c,
                            _ => throw new InvalidOperationException()
                        });
                        break;
                }
                bytes.Add(0x21);
                bytes.Number(i);
            }
            Load(body.Result);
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

/// <summary>Initial scalar subset for single-module static int32 entry points.</summary>
public static class Compilation
{
    public static byte[] CompileWasm(Stream assembly)
    {
        using var pe = new PEReader(assembly, PEStreamOptions.LeaveOpen);
        return Wasm.Emit(Import.Read(pe));
    }
}
