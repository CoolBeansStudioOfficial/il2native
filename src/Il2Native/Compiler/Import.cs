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
            if (!body.ExceptionRegions.IsEmpty)
                throw new NotSupportedException("Exception regions");
            int localCount = 0;
            if (!body.LocalSignature.IsNil)
            {
                var signature = metadata.GetBlobReader(metadata.GetStandaloneSignature(body.LocalSignature).Signature);
                if (signature.ReadByte() != 7) throw new BadImageFormatException("Invalid local signature");
                localCount = signature.ReadCompressedInteger();
                if (localCount < 0 || localCount > ushort.MaxValue || signature.RemainingBytes != localCount)
                    throw new NotSupportedException("Expected simple local types");
                for (int i = 0; i < localCount; i++)
                    if (signature.ReadByte() != 8) throw new NotSupportedException("Expected int32 local");
            }
            if (localCount != 0 && !body.LocalVariablesInitialized)
                throw new NotSupportedException("Locals without initialization");
            var instructions = Instructions(body, out var leaders);
            var ops = new List<Operation>();
            var operands = new List<int>();
            var blocks = new List<Block>();
            var ids = new Dictionary<int, int>();
            var pending = new List<(int Offset, int Height)>();
            var stack = new Stack<int>();

            int Target(int address)
            {
                if (!instructions.ContainsKey(address))
                    throw new BadImageFormatException("Branch outside instruction boundaries");
                if (ids.TryGetValue(address, out int index))
                {
                    if (pending[index].Height != stack.Count)
                        throw new BadImageFormatException("Inconsistent stack height at join");
                    return index;
                }
                ids.Add(address, pending.Count);
                pending.Add((address, stack.Count));
                return pending.Count - 1;
            }

            void Push(int value)
            {
                if (stack.Count >= body.MaxStack) throw new BadImageFormatException("Invalid maxstack");
                stack.Push(value);
            }
            int Pop() => stack.TryPop(out int value) ? value : throw new BadImageFormatException("Stack underflow");

            Target(0);
            for (int index = 0; index < pending.Count; index++)
            {
                var (entryOffset, height) = pending[index];
                int first = ops.Count;
                int parameters = arity + localCount + height;
                for (int i = 0; i < parameters; i++)
                    ops.Add(new(Op.Parameter, entryOffset));
                var arguments = Enumerable.Range(first, arity).ToArray();
                var locals = Enumerable.Range(first + arity, localCount).ToArray();
                stack.Clear();
                for (int i = 0; i < height; i++) Push(first + arity + localCount + i);

                void Finish(int value, int taken = -1, int other = -1, int cases = 0)
                {
                    blocks.Add(new(entryOffset, first, parameters, ops.Count, value, taken, other, operands.Count, cases));
                    if (taken < 0) return;
                    operands.AddRange(arguments);
                    operands.AddRange(locals);
                    operands.AddRange(stack.Reverse());
                }

                int next = entryOffset;
                while (true)
                {
                    int offset = next;
                    if (offset != entryOffset && leaders.Contains(offset))
                    {
                        Finish(-1, Target(offset));
                        break;
                    }
                    if (!instructions.TryGetValue(offset, out var instruction))
                        throw new BadImageFormatException("Missing terminator");
                    var (code, operand, end, targets) = instruction;
                    next = end;
                    int Compare(Op kind)
                    {
                        int right = Pop(), left = Pop();
                        ops.Add(new(kind, offset, left, right));
                        return ops.Count - 1;
                    }
                    if (code == 0) continue;
                    if (code == 0x2a)
                    {
                        if (stack.Count != 1) throw new BadImageFormatException("Invalid return stack");
                        Finish(Pop());
                        break;
                    }
                    if (code is >= 0x02 and <= 0x0e or 0x10 or 0x11 or 0x13 or 0xfe09 or 0xfe0b or 0xfe0c or 0xfe0e)
                    {
                        int slot = operand;
                        bool argument = code is <= 0x05 or 0x0e or 0x10 or 0xfe09 or 0xfe0b;
                        var slots = argument ? arguments : locals;
                        if (slot >= slots.Length) throw new BadImageFormatException("Slot out of range");
                        if (code is >= 0x0a and <= 0x0d or 0x10 or 0x13 or 0xfe0b or 0xfe0e)
                        {
                            slots[slot] = Pop();
                            continue;
                        }
                        Push(slots[slot]);
                        continue;
                    }
                    if (code is >= 0x2b and <= 0x37)
                    {
                        int condition = -1;
                        if (code is 0x2c or 0x2d) condition = Pop();
                        if (code >= 0x2e) condition = Compare(BranchComparison(code));
                        int taken = Target(operand);
                        int other = code == 0x2b ? -1 : Target(next);
                        if (code == 0x2c) (taken, other) = (other, taken);
                        Finish(condition, taken, other);
                        break;
                    }
                    if (code is >= 0xfe01 and <= 0xfe05)
                    {
                        Push(Compare(code switch
                        {
                            0xfe01 => Op.Equal, 0xfe02 => Op.Greater, 0xfe03 => Op.GreaterUnsigned,
                            0xfe04 => Op.Less, _ => Op.LessUnsigned
                        }));
                        continue;
                    }
                    if (targets != null)
                    {
                        int selector = Pop();
                        foreach (int target in targets) operands.Add(Target(target));
                        Finish(selector, Target(next), cases: targets.Length);
                        break;
                    }
                    if (code == 0x25)
                    {
                        int value = Pop();
                        Push(value);
                        Push(value);
                        continue;
                    }
                    if (code == 0x26) { Pop(); continue; }
                    Operation op;
                    switch (code)
                    {
                        case >= 0x15 and <= 0x1e:
                            op = new(Op.Constant, offset, Constant: code - 0x16);
                            break;
                        case 0x1f or 0x20:
                            op = new(Op.Constant, offset, Constant: operand);
                            break;
                        case 0x28:
                            var callee = Resolve(operand);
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
                    Push(ops.Count);
                    ops.Add(op);
                }
            }
            return new(id, arity, [.. ops], [.. operands], [.. blocks]);
        }
    }

    private static Op BranchComparison(int code) => code switch
    {
        0x2e => Op.Equal, 0x2f => Op.AtLeast, 0x30 => Op.Greater, 0x31 => Op.AtMost, 0x32 => Op.Less,
        0x33 => Op.NotEqual, 0x34 => Op.AtLeastUnsigned, 0x35 => Op.GreaterUnsigned,
        0x36 => Op.AtMostUnsigned, 0x37 => Op.LessUnsigned, _ => throw new InvalidOperationException()
    };

    private readonly record struct Instruction(int Code, int Operand, int End, int[]? Targets = null);

    private static Dictionary<int, Instruction> Instructions(MethodBodyBlock body, out HashSet<int> leaders)
    {
        var reader = body.GetILReader();
        var result = new Dictionary<int, Instruction>();
        leaders = [0];
        while (reader.RemainingBytes > 0)
        {
            int offset = reader.Offset;
            int code = reader.ReadByte();
            if (code == 0xfe) code = 0xfe00 | reader.ReadByte();
            if (code == 0x45)
            {
                uint count = reader.ReadUInt32();
                if (count > reader.RemainingBytes / 4)
                    throw new BadImageFormatException("Truncated switch table");
                int end = reader.Offset + (int)count * 4;
                leaders.Add(end);
                var targets = new int[count];
                for (int i = 0; i < targets.Length; i++)
                {
                    long address = (long)end + reader.ReadInt32();
                    if (address < 0 || address >= reader.Length)
                        throw new BadImageFormatException("Invalid switch target");
                    leaders.Add(targets[i] = (int)address);
                }
                result.Add(offset, new(code, 0, end, targets));
                continue;
            }
            int operand = code switch
            {
                >= 2 and <= 5 => code - 2,
                >= 6 and <= 9 => code - 6,
                >= 10 and <= 13 => code - 10,
                0x0e or 0x10 or 0x11 or 0x13 => reader.ReadByte(),
                0xfe09 or 0xfe0b or 0xfe0c or 0xfe0e => reader.ReadUInt16(),
                0x1f or >= 0x2b and <= 0x37 => reader.ReadSByte(),
                0x20 or 0x28 or >= 0x38 and <= 0x44 => reader.ReadInt32(),
                0 or >= 0x15 and <= 0x1e or 0x25 or 0x26 or 0x2a or >= 0x58 and <= 0x5a
                    or >= 0xfe01 and <= 0xfe05 => 0,
                _ => throw new NotSupportedException($"IL_{offset:X4}, opcode 0x{code:X2}")
            };
            if (code is >= 0x2b and <= 0x44)
            {
                if (code >= 0x38) code -= 13;
                operand = checked(reader.Offset + operand);
                leaders.Add(operand);
                leaders.Add(reader.Offset);
            }
            result.Add(offset, new(code, operand, reader.Offset));
        }
        foreach (int target in leaders)
            if (target != reader.Offset && !result.ContainsKey(target))
                throw new BadImageFormatException("Invalid branch target");
        return result;
    }
}
