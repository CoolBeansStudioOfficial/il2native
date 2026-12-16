using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Il2Native.Compiler;

internal static class Import
{
    internal static FrozenProgram Read(PEReader pe)
    {
        var header = pe.PEHeaders.CorHeader ?? throw new BadImageFormatException("Missing CLI header");
        if ((header.Flags & CorFlags.NativeEntryPoint) != 0)
            throw new NotSupportedException("Native entry point");
        var metadata = pe.GetMetadataReader();
        RejectInitializer(metadata.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(1)));

        void RejectInitializer(TypeDefinition type)
        {
            foreach (var member in type.GetMethods())
                if (metadata.StringComparer.Equals(metadata.GetMethodDefinition(member).Name, ".cctor"))
                    throw new NotSupportedException("Type initialization");
        }

        Definition Resolve(int token)
        {
            int row = token & 0xffffff;
            if ((token >> 24) != 6 || row == 0 || row > metadata.MethodDefinitions.Count)
                throw new NotSupportedException($"Expected local MethodDef, got 0x{token:X8}");
            return new(row);
        }

        var arities = new Dictionary<Definition, int>();
        var entry = Resolve(header.EntryPointTokenOrRelativeVirtualAddress);
        if (Arity(entry) != 0) throw new NotSupportedException("Expected parameterless entry");
        return Scan.From(entry, Decode);

        int Arity(Definition id)
        {
            if (arities.TryGetValue(id, out int count)) return count;
            var method = metadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(id.Row));
            var type = metadata.GetTypeDefinition(method.GetDeclaringType());
            var signature = metadata.GetBlobReader(method.Signature);
            // Default calling convention, ELEMENT_TYPE_I4 return and parameters.
            if (!method.Attributes.HasFlag(MethodAttributes.Static) || method.RelativeVirtualAddress == 0 ||
                method.ImplAttributes != MethodImplAttributes.IL || type.GetGenericParameters().Count != 0 ||
                signature.ReadByte() != 0)
                throw new NotSupportedException($"Expected static int32 IL method at row {id.Row}");
            count = signature.ReadCompressedInteger();
            if (count < 0 || signature.ReadByte() != 8)
                throw new NotSupportedException($"Expected static int32 return at row {id.Row}");
            for (int i = 0; i < count; i++)
                if (signature.ReadByte() != 8)
                    throw new NotSupportedException($"Expected int32 parameter {i} at row {id.Row}");
            if (signature.RemainingBytes != 0) throw new BadImageFormatException("Trailing signature bytes");
            RejectInitializer(type);
            arities.Add(id, count);
            return count;
        }

        Template Decode(Definition id)
        {
            int arity = Arity(id);
            var method = metadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(id.Row));
            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            if (!body.ExceptionRegions.IsEmpty || !body.LocalSignature.IsNil)
                throw new NotSupportedException("Exception regions or locals");
            var reader = body.GetILReader();
            var ops = new List<Operation>();
            var operands = new List<int>();
            var stack = new Stack<int>();
            int Pop() => stack.TryPop(out int value) ? value : throw new BadImageFormatException("Stack underflow");
            while (reader.RemainingBytes > 0)
            {
                int offset = reader.Offset;
                byte code = reader.ReadByte();
                if (code == 0) continue;
                if (code == 0x2a)
                {
                    if (stack.Count != 1 || reader.RemainingBytes != 0)
                        throw new BadImageFormatException("Expected one final return value");
                    return new(id, arity, [.. ops], [.. operands], Pop());
                }
                Operation op;
                switch (code)
                {
                    case >= 0x02 and <= 0x05:
                    case 0x0e:
                    case 0xfe when reader.ReadByte() == 0x09:
                        int arg = code switch { 0xfe => reader.ReadUInt16(), 0x0e => reader.ReadByte(), _ => code - 2 };
                        if (arg >= arity) throw new BadImageFormatException("Argument out of range");
                        op = new(Op.Argument, offset, arg);
                        break;
                    case >= 0x15 and <= 0x1e:
                        op = new(Op.Constant, offset, Constant: code - 0x16);
                        break;
                    case 0x1f:
                        op = new(Op.Constant, offset, Constant: reader.ReadSByte());
                        break;
                    case 0x20:
                        op = new(Op.Constant, offset, Constant: reader.ReadInt32());
                        break;
                    case 0x28:
                        var callee = Resolve(reader.ReadInt32());
                        int count = Arity(callee);
                        int start = operands.Count;
                        for (int i = 0; i < count; i++) operands.Add(Pop());
                        operands.Reverse(start, count);
                        op = new(Op.Call, offset, start, count, Callee: callee);
                        break;
                    case 0x58 or 0x59 or 0x5a:
                        int right = Pop(), left = Pop();
                        op = new(code == 0x58 ? Op.Add : code == 0x59 ? Op.Subtract : Op.Multiply,
                            offset, left, right);
                        break;
                    default:
                        throw new NotSupportedException($"Method row {id.Row}, IL_{offset:X4}, opcode 0x{code:X2}");
                }
                stack.Push(ops.Count);
                ops.Add(op);
                if (stack.Count > body.MaxStack) throw new BadImageFormatException("Invalid maxstack");
            }
            throw new BadImageFormatException("Missing return");
        }
    }
}
