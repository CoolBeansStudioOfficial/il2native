using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

using Il2Native.Compiler;

namespace Il2Native.Compiler.Tests.ScalarBaseline;

internal static class Import
{
    internal static FrozenProgram Read(AssemblySet modules, AddressWidth width = AddressWidth.Bits32)
    {
        var native = width == AddressWidth.Bits64 ? Scalar.NativeI64 : Scalar.I32;
        var nativeUnsigned = width == AddressWidth.Bits64 ? Scalar.NativeU64 : Scalar.U32;
        // Keep CLI native integers distinct from fixed i64 through mixed-width arithmetic.
        static Scalar Evaluation(Scalar type) => type is Scalar.NativeI64 or Scalar.NativeU64
            ? Scalar.NativeI64 : type.StackType();
        static Scalar Physical(Scalar type) => type switch
        {
            Scalar.NativeI64 => Scalar.I64, Scalar.NativeU64 => Scalar.U64, _ => type
        };
        var primary = modules[modules.Root];
        var header = primary.PEHeaders.CorHeader ?? throw new BadImageFormatException("Missing CLI header");
        if ((header.Flags & CorFlags.NativeEntryPoint) != 0)
            throw new NotSupportedException("Native entry point");
        var initializers = new Dictionary<(int, TypeDefinitionHandle), Definition?>();
        Definition? Initializer(int module, TypeDefinitionHandle handle)
        {
            if (initializers.TryGetValue((module, handle), out var known)) return known;
            var metadata = modules[module].GetMetadataReader();
            var type = metadata.GetTypeDefinition(handle);
            Definition? result = null;
            foreach (var member in type.GetMethods())
            {
                if (metadata.StringComparer.Equals(metadata.GetMethodDefinition(member).Name, ".cctor"))
                {
                    if (result.HasValue) throw new BadImageFormatException("Multiple type initializers");
                    result = new(module, MetadataTokens.GetRowNumber(member));
                }
            }
            if (result.HasValue && MetadataTokens.GetRowNumber(handle) == 1)
                throw new NotSupportedException("Module initializer");
            return initializers[(module, handle)] = result;
        }

        var signatures = new Dictionary<Definition, Signature>();
        var fields = new Dictionary<FieldId, StaticField>();
        var roots = new List<Export>();
        if (header.EntryPointTokenOrRelativeVirtualAddress != 0)
        {
            if (header.EntryPointTokenOrRelativeVirtualAddress >> 24 != 6)
                throw new NotSupportedException("Expected MethodDef entry point");
            var entry = modules.Resolve(modules.Root, header.EntryPointTokenOrRelativeVirtualAddress);
            if (GetSignature(entry).Parameters.Length != 0)
                throw new NotSupportedException("Expected parameterless entry");
            roots.Add(new("main", entry));
        }
        foreach (var export in NamedExports.Read(modules.Root, primary.GetMetadataReader()))
        {
            var signature = GetSignature(export.Method);
            if (signature.Parameters.Any(p => Physical(p) is not (Scalar.I32 or Scalar.U32 or Scalar.I64 or Scalar.U64 or Scalar.F32 or Scalar.F64)) ||
                Physical(signature.Result) is not (Scalar.Void or Scalar.I32 or Scalar.U32 or Scalar.I64 or Scalar.U64 or Scalar.F32 or Scalar.F64))
                throw new NotSupportedException($"Unsupported export ABI for '{export.Name}'");
            roots.Add(export);
        }
        return Scan.From(roots, Decode, width);

        Scalar ReadType(ref BlobReader reader, bool allowVoid = false)
        {
            byte element = reader.ReadByte();
            if (element != 0x0f) return Primitive(element, allowVoid);
            do { element = reader.ReadByte(); } while (element == 0x0f);
            Primitive(element, true);
            return nativeUnsigned;
        }

        Scalar Primitive(byte element, bool allowVoid) => element switch
        {
            1 when allowVoid => Scalar.Void,
            2 => Scalar.Boolean, 3 => Scalar.Char, 4 => Scalar.I8, 5 => Scalar.U8,
            6 => Scalar.I16, 7 => Scalar.U16,
            8 => Scalar.I32, 9 => Scalar.U32, 10 => Scalar.I64, 11 => Scalar.U64,
            12 => Scalar.F32, 13 => Scalar.F64,
            0x18 => native, 0x19 => nativeUnsigned,
            var code => throw new NotSupportedException($"Unsupported signature element 0x{code:X2}")
        };

        StaticField GetStatic(FieldId id)
        {
            if (fields.TryGetValue(id, out var cached)) return cached;
            var metadata = modules[id.Module].GetMetadataReader();
            var field = metadata.GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(id.Row));
            var owner = field.GetDeclaringType();
            const FieldAttributes unsupported = FieldAttributes.Literal | FieldAttributes.HasFieldRVA;
            if ((field.Attributes & (FieldAttributes.Static | unsupported)) != FieldAttributes.Static ||
                metadata.GetTypeDefinition(owner).GetGenericParameters().Count != 0 ||
                field.GetCustomAttributes().Count != 0)
                throw new NotSupportedException($"Expected ordinary static field {id}");
            Initializer(id.Module, MetadataTokens.TypeDefinitionHandle(1));
            var signature = metadata.GetBlobReader(field.Signature);
            if (signature.ReadByte() != 6) throw new BadImageFormatException("Invalid field signature");
            var type = ReadType(ref signature);
            if (signature.RemainingBytes != 0) throw new BadImageFormatException("Trailing field signature bytes");
            return fields[id] = new(id, type, Initializer(id.Module, owner),
                field.Attributes.HasFlag(FieldAttributes.InitOnly));
        }

        Signature GetSignature(Definition id)
        {
            if (signatures.TryGetValue(id, out var cached)) return cached;
            var metadata = modules[id.Module].GetMetadataReader();
            var method = metadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(id.Row));
            var type = metadata.GetTypeDefinition(method.GetDeclaringType());
            var signature = metadata.GetBlobReader(method.Signature);
            // Static methods with the default calling convention.
            if (!method.Attributes.HasFlag(MethodAttributes.Static) || method.RelativeVirtualAddress == 0 ||
                method.ImplAttributes != MethodImplAttributes.IL || type.GetGenericParameters().Count != 0 ||
                signature.ReadByte() != 0)
                throw new NotSupportedException($"Expected static IL method at row {id.Row}");
            int count = signature.ReadCompressedInteger();
            if (count < 0 || count >= signature.RemainingBytes) throw new BadImageFormatException("Invalid arity");
            var result = ReadType(ref signature, allowVoid: true);
            var parameters = new Scalar[count];
            for (int i = 0; i < count; i++) parameters[i] = ReadType(ref signature);
            if (signature.RemainingBytes != 0) throw new BadImageFormatException("Trailing signature bytes");
            Initializer(id.Module, MetadataTokens.TypeDefinitionHandle(1));
            var decoded = new Signature(result, [.. parameters]);
            signatures.Add(id, decoded);
            return decoded;
        }

        int SizeOf(MetadataReader metadata, int token)
        {
            EntityHandle handle = MetadataTokens.EntityHandle(token);
            if (handle.IsNil) throw new BadImageFormatException("Missing sizeof type");
            if (handle.Kind == HandleKind.TypeSpecification)
            {
                var spec = metadata.GetTypeSpecification((TypeSpecificationHandle)handle);
                var reader = metadata.GetBlobReader(spec.Signature);
                var element = ReadType(ref reader);
                if (reader.RemainingBytes != 0) throw new BadImageFormatException("Trailing sizeof signature");
                return element.ByteSize();
            }
            if (handle.Kind == HandleKind.TypeReference)
            {
                var type = metadata.GetTypeReference((TypeReferenceHandle)handle);
                if (type.ResolutionScope.Kind == HandleKind.AssemblyReference &&
                    metadata.StringComparer.Equals(type.Namespace, "System"))
                {
                    var assembly = metadata.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
                    if (metadata.GetString(assembly.Name) is "System.Runtime" or "System.Private.CoreLib" or "mscorlib")
                        return metadata.GetString(type.Name) switch
                        {
                            "IntPtr" or "UIntPtr" => native.ByteSize(),
                            "Boolean" or "Byte" or "SByte" => 1,
                            "Char" or "Int16" or "UInt16" => 2,
                            "Int32" or "UInt32" or "Single" => 4,
                            "Int64" or "UInt64" or "Double" => 8,
                            _ => throw new NotSupportedException("sizeof non-primitive framework type")
                        };
                }
            }
            throw new NotSupportedException($"Unsupported sizeof token 0x{token:X8}");
        }

        Template Decode(Definition id)
        {
            var methodType = GetSignature(id);
            var pe = modules[id.Module];
            var metadata = pe.GetMetadataReader();
            int arity = methodType.Parameters.Length;
            Scalar[] localTypes = [];
            var method = metadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(id.Row));
            var owner = method.GetDeclaringType();
            var initializer = Initializer(id.Module, owner);
            bool isInitializer = initializer == id;
            if (isInitializer && (arity != 0 || methodType.Result != Scalar.Void))
                throw new BadImageFormatException("Expected parameterless void initializer");
            bool precise = !metadata.GetTypeDefinition(owner).Attributes.HasFlag(TypeAttributes.BeforeFieldInit);
            var body = pe.GetMethodBody(method.RelativeVirtualAddress);
            if (!body.ExceptionRegions.IsEmpty)
                throw new NotSupportedException("Exception regions");
            int localCount = 0;
            if (!body.LocalSignature.IsNil)
            {
                var signature = metadata.GetBlobReader(metadata.GetStandaloneSignature(body.LocalSignature).Signature);
                if (signature.ReadByte() != 7) throw new BadImageFormatException("Invalid local signature");
                localCount = signature.ReadCompressedInteger();
                if (localCount < 0 || localCount > ushort.MaxValue || signature.RemainingBytes < localCount)
                    throw new NotSupportedException("Expected simple local types");
                localTypes = new Scalar[localCount];
                for (int i = 0; i < localCount; i++) localTypes[i] = ReadType(ref signature);
                if (signature.RemainingBytes != 0) throw new BadImageFormatException("Trailing local signature bytes");
            }
            if (localCount != 0 && !body.LocalVariablesInitialized)
                throw new NotSupportedException("Locals without initialization");
            var instructions = Instructions(body, out var leaders);
            var ops = new List<Operation>();
            var operands = new List<int>();
            var blocks = new List<Block>();
            var ids = new Dictionary<int, int>();
            var pending = new List<(int Offset, Scalar[] Stack)>();
            var stack = new Stack<int>();

            int Target(int address)
            {
                if (!instructions.ContainsKey(address))
                    throw new BadImageFormatException("Branch outside instruction boundaries");
                if (ids.TryGetValue(address, out int index))
                {
                    if (pending[index].Stack.Length != stack.Count)
                        throw new BadImageFormatException("Inconsistent stack height at join");
                    int slot = stack.Count;
                    foreach (int value in stack)
                        if (pending[index].Stack[--slot] != ops[value].Type)
                            throw new BadImageFormatException("Inconsistent stack types at join");
                    return index;
                }
                ids.Add(address, pending.Count);
                pending.Add((address, stack.Reverse().Select(value => ops[value].Type).ToArray()));
                return pending.Count - 1;
            }

            void Push(int value)
            {
                if (stack.Count >= body.MaxStack) throw new BadImageFormatException("Invalid maxstack");
                stack.Push(value);
            }
            int Pop() => stack.TryPop(out int value) ? value : throw new BadImageFormatException("Stack underflow");

            int Expect(Scalar type)
            {
                int value = Pop();
                if (ops[value].Type.StackType() != type.StackType())
                    throw new BadImageFormatException($"Expected {type.StackType()}, found {ops[value].Type}");
                return value;
            }

            // Small integers have an i32 evaluation-stack representation. Truncate at
            // storage boundaries and preserve the extension required on the next load.
            int Narrow(int value, Scalar type, int offset)
            {
                if (ops[value].Type.IsFloat())
                {
                    // Float conversions saturate at the destination width. Integer
                    // narrowing below intentionally wraps instead.
                    ops.Add(new(type switch
                    {
                        Scalar.I8 => Op.TruncateI8, Scalar.U8 => Op.TruncateU8,
                        Scalar.I16 => Op.TruncateI16, Scalar.U16 => Op.TruncateU16,
                        _ => throw new InvalidOperationException()
                    }, offset, value));
                    return ops.Count - 1;
                }
                Op kind = type switch
                {
                    Scalar.I8 => Op.SignedByte, Scalar.U8 or Scalar.Boolean => Op.UnsignedByte,
                    Scalar.I16 => Op.SignedShort, Scalar.U16 or Scalar.Char => Op.UnsignedShort,
                    _ => throw new InvalidOperationException()
                };
                if (ops[value].Kind == kind) return value;
                ops.Add(new(kind, offset, value));
                return ops.Count - 1;
            }

            int Store(Scalar type, int offset)
            {
                int value = Expect(type);
                return type is Scalar.I8 or Scalar.U8 or Scalar.I16 or Scalar.U16 or Scalar.Char or Scalar.Boolean
                    ? Narrow(value, type, offset) : value;
            }

            Target(0);
            for (int index = 0; index < pending.Count; index++)
            {
                var (entryOffset, incoming) = pending[index];
                int height = incoming.Length;
                int first = ops.Count;
                int parameters = arity + localCount + height;
                for (int i = 0; i < parameters; i++)
                {
                    var type = i < arity ? methodType.Parameters[i] :
                        i < arity + localCount ? localTypes[i - arity] : incoming[i - arity - localCount];
                    ops.Add(new(Op.Parameter, entryOffset, Type: Evaluation(type)));
                }
                var arguments = Enumerable.Range(first, arity).ToArray();
                var locals = Enumerable.Range(first + arity, localCount).ToArray();
                stack.Clear();
                for (int i = 0; i < height; i++) Push(first + arity + localCount + i);

                // Normal calls put initialization into reachability, effect summaries and demand.
                // The initializer itself owns the once guard, including during recursive entry.
                HashSet<Definition>? ensured = null;
                void Ensure(Definition? target, int origin)
                {
                    if (target is not { } ctor || ctor == id || !(ensured ??= []).Add(ctor)) return;
                    ops.Add(new(Op.Call, origin, operands.Count, 0, Callee: ctor, Type: Scalar.Void));
                }
                if (index == 0 && precise) Ensure(initializer, entryOffset);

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
                    var (code, operand, end, targets, _) = instruction;
                    next = end;
                    (int Left, int Right) BinaryOperands()
                    {
                        int right = Pop(), left = Pop();
                        var a = ops[left].Type;
                        var b = ops[right].Type;
                        if (a == b) return (left, right);
                        if (a == Scalar.NativeI64 && b == Scalar.I32 || b == Scalar.NativeI64 && a == Scalar.I32)
                        {
                            int extended = ops.Count;
                            ops.Add(new(Op.Extend, offset, a == Scalar.I32 ? left : right, Type: Scalar.NativeI64));
                            return a == Scalar.I32 ? (extended, right) : (left, extended);
                        }
                        throw new BadImageFormatException($"Mismatched binary operands {a} and {b} at IL_{offset:X4}");
                    }
                    int Compare(Op kind)
                    {
                        var (left, right) = BinaryOperands();
                        ops.Add(new(kind, offset, left, right));
                        return ops.Count - 1;
                    }
                    if (code == 0) continue;
                    if (code == 0x2a)
                    {
                        int result = methodType.Result == Scalar.Void ? -1 : Store(methodType.Result, offset);
                        if (stack.Count != 0) throw new BadImageFormatException("Invalid return stack");
                        Finish(result);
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
                            slots[slot] = Store(argument ? methodType.Parameters[slot] : localTypes[slot], offset);
                            continue;
                        }
                        Push(slots[slot]);
                        continue;
                    }
                    if (code is >= 0x2b and <= 0x37)
                    {
                        int condition = -1;
                        if (code is 0x2c or 0x2d)
                        {
                            condition = Pop();
                            if (ops[condition].Type.IsFloat()) throw new BadImageFormatException("Floating branch condition");
                        }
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
                        int selector = Expect(Scalar.I32);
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
                        case 0xfe0f:
                            int size = Pop();
                            if (stack.Count != 0 || ops[size].Type.IsFloat())
                                throw new BadImageFormatException("Invalid localloc stack");
                            if (ops[size].Type == Scalar.I32 && width == AddressWidth.Bits64)
                            {
                                ops.Add(new(Op.ExtendUnsigned, offset, size, Type: native));
                                size = ops.Count - 1;
                            }
                            if (ops[size].Type != native)
                                throw new BadImageFormatException("Expected native localloc size");
                            op = new(Op.StackAllocate, offset, size, Type: native);
                            break;
                        case 0xfe1c:
                            op = new(Op.Constant, offset, Constant: SizeOf(metadata, operand));
                            break;
                        case >= 0x15 and <= 0x1e:
                            op = new(Op.Constant, offset, Constant: code - 0x16);
                            break;
                        case 0x1f or 0x20:
                            op = new(Op.Constant, offset, Constant: operand);
                            break;
                        case 0x21:
                            op = new(Op.Constant, offset, Constant: instruction.Wide, Type: Scalar.I64);
                            break;
                        case 0x22 or 0x23:
                            op = new(Op.Constant, offset, Constant: code == 0x22 ? operand : instruction.Wide,
                                Type: code == 0x22 ? Scalar.F32 : Scalar.F64);
                            break;
                        case 0x6b or 0x6c or 0x76:
                            int input = Pop();
                            var precision = code == 0x6b ? Scalar.F32 : Scalar.F64;
                            if (code == 0x76 && ops[input].Type.IsFloat())
                                throw new BadImageFormatException("Expected integer for conv.r.un");
                            if (ops[input].Type == precision)
                            {
                                Push(input);
                                continue;
                            }
                            op = new(code == 0x76 ? Op.FloatConvertUnsigned : Op.FloatConvert, offset, input,
                                Type: precision);
                            break;
                        case >= 0x82 and <= 0x8b or >= 0xb3 and <= 0xba or 0xd4 or 0xd5:
                            var destination = code switch
                            {
                                0x82 or 0xb3 => Scalar.I8, 0x86 or 0xb4 => Scalar.U8,
                                0x83 or 0xb5 => Scalar.I16, 0x87 or 0xb6 => Scalar.U16,
                                0x84 or 0xb7 => Scalar.I32, 0x88 or 0xb8 => Scalar.U32,
                                0x85 or 0xb9 => Scalar.I64, 0x89 or 0xba => Scalar.U64,
                                0x8a or 0xd4 => native, 0x8b or 0xd5 => nativeUnsigned,
                                _ => throw new InvalidOperationException()
                            };
                            op = new(code < 0xb3 ? Op.CheckedConvertUnsignedSource : Op.CheckedConvert,
                                offset, Pop(), Type: Evaluation(destination), StorageType: Physical(destination));
                            break;
                        case 0x67 or 0x68 or 0xd1 or 0xd2:
                            Push(Narrow(Pop(), code switch
                            {
                                0x67 => Scalar.I8, 0x68 => Scalar.I16, 0xd1 => Scalar.U16, _ => Scalar.U8
                            }, offset));
                            continue;
                        case 0x69 or 0x6d or 0x6a or 0x6e or 0xd3 or 0xe0:
                            int source = Pop();
                            bool signed = code is 0x69 or 0x6a or 0xd3;
                            var targetType = code switch
                            {
                                0xd3 or 0xe0 => native, 0x69 or 0x6d => Scalar.I32, _ => Scalar.I64
                            };
                            if (ops[source].Type.IsFloat())
                            {
                                op = new(signed ? Op.TruncateSigned : Op.TruncateUnsigned,
                                    offset, source, Type: targetType);
                                break;
                            }
                            if (ops[source].Type == targetType)
                            {
                                Push(source);
                                continue;
                            }
                            op = new(ops[source].Type.StackType() == targetType.StackType() ? Op.Copy :
                                targetType == Scalar.I32 ? Op.Wrap : signed ? Op.Extend : Op.ExtendUnsigned,
                                offset, source, Type: targetType);
                            break;
                        case >= 0x46 and <= 0x4f or >= 0x52 and <= 0x57 or 0xdf:
                            var storage = code switch
                            {
                                0x46 or 0x52 => Scalar.I8, 0x47 => Scalar.U8,
                                0x48 or 0x53 => Scalar.I16, 0x49 => Scalar.U16,
                                0x4a or 0x54 => Scalar.I32, 0x4b => Scalar.U32,
                                0x4c or 0x55 => Scalar.I64, 0x4d or 0xdf => native,
                                0x4e or 0x56 => Scalar.F32, 0x4f or 0x57 => Scalar.F64,
                                _ => throw new InvalidOperationException()
                            };
                            bool write = code >= 0x52;
                            int data = write ? Expect(storage) : -1;
                            op = new(write ? Op.StoreIndirect : Op.LoadIndirect, offset, Expect(native), data,
                                Type: write ? Scalar.Void : Evaluation(storage), StorageType: Physical(storage));
                            break;
                        case 0x7e or 0x80:
                            var field = GetStatic(modules.ResolveField(id.Module, operand));
                            if (code == 0x80 && field.ReadOnly && field.Initializer != id)
                                throw new BadImageFormatException("Write outside readonly field initializer");
                            Ensure(field.Initializer, offset);
                            op = code == 0x7e
                                ? new(Op.LoadStatic, offset, Field: field, Type: Evaluation(field.Type))
                                : new(Op.StoreStatic, offset, Store(field.Type, offset), Field: field, Type: Scalar.Void);
                            break;
                        case 0x28:
                            var callee = modules.Resolve(id.Module, operand);
                            var targetMetadata = modules[callee.Module].GetMetadataReader();
                            var targetMethod = targetMetadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(callee.Row));
                            if (targetMetadata.StringComparer.Equals(targetMethod.Name, ".cctor"))
                                throw new NotSupportedException("Explicit direct call to type initializer");
                            var called = GetSignature(callee);
                            int count = called.Parameters.Length;
                            int start = operands.Count;
                            for (int i = count - 1; i >= 0; i--) operands.Add(Store(called.Parameters[i], offset));
                            operands.Reverse(start, count);
                            op = new(Op.Call, offset, start, count, Callee: callee, Type: Evaluation(called.Result));
                            break;
                        case 0x65 or 0x66:
                            int unary = Pop();
                            op = new(code == 0x65 ? Op.Negate : Op.Complement, offset, unary, Type: ops[unary].Type);
                            break;
                        case 0x62 or 0x63 or 0x64:
                            int shift = Expect(Scalar.I32), shifted = Pop();
                            op = new(code switch
                            {
                                0x62 => Op.ShiftLeft, 0x63 => Op.ShiftRight, _ => Op.ShiftRightUnsigned
                            }, offset, shifted, shift, Type: ops[shifted].Type);
                            break;
                        case >= 0x58 and <= 0x61 or >= 0xd6 and <= 0xdb:
                            var (left, right) = BinaryOperands();
                            if (code == 0x5d && ops[left].Type.IsFloat())
                                throw new NotSupportedException("Floating remainder");
                            op = new(code switch
                            {
                                0x58 => Op.Add, 0x59 => Op.Subtract, 0x5a => Op.Multiply,
                                0x5b => ops[left].Type.IsFloat() ? Op.FloatDivide : Op.Divide,
                                0x5c => Op.DivideUnsigned, 0x5d => Op.Remainder, 0x5e => Op.RemainderUnsigned,
                                0x5f => Op.And, 0x60 => Op.Or, 0x61 => Op.Xor,
                                0xd6 => Op.CheckedAdd, 0xd7 => Op.CheckedAddUnsigned,
                                0xd8 => Op.CheckedMultiply, 0xd9 => Op.CheckedMultiplyUnsigned,
                                0xda => Op.CheckedSubtract, 0xdb => Op.CheckedSubtractUnsigned,
                                _ => throw new InvalidOperationException()
                            }, offset, left, right, Type: ops[left].Type);
                            break;
                        default:
                            throw new NotSupportedException($"Method row {id.Row}, IL_{offset:X4}, opcode 0x{code:X2}");
                    }
                    if (op.Type != Scalar.Void) Push(ops.Count);
                    ops.Add(op);
                }
            }
            for (int i = 0; i < ops.Count; i++)
                if (ops[i].Type == Scalar.NativeI64) ops[i] = ops[i] with { Type = Scalar.I64 };
            return new(id, methodType, [.. ops], [.. operands], [.. blocks], isInitializer);
        }
    }

    private static Op BranchComparison(int code) => code switch
    {
        0x2e => Op.Equal, 0x2f => Op.AtLeast, 0x30 => Op.Greater, 0x31 => Op.AtMost, 0x32 => Op.Less,
        0x33 => Op.NotEqual, 0x34 => Op.AtLeastUnsigned, 0x35 => Op.GreaterUnsigned,
        0x36 => Op.AtMostUnsigned, 0x37 => Op.LessUnsigned, _ => throw new InvalidOperationException()
    };

    private readonly record struct Instruction(int Code, int Operand, int End, int[]? Targets = null, long Wide = 0);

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
            if (code is 0x21 or 0x23)
            {
                long bits = reader.ReadInt64();
                result.Add(offset, new(code, 0, reader.Offset, Wide: bits));
                continue;
            }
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
                0x20 or 0x22 or 0x28 or 0x7e or 0x80 or 0xfe1c or >= 0x38 and <= 0x44 => reader.ReadInt32(),
                0 or >= 0x15 and <= 0x1e or 0x25 or 0x26 or 0x2a or >= 0x46 and <= 0x4f
                    or >= 0x52 and <= 0x6e or 0xdf
                    or 0x76 or >= 0x82 and <= 0x8b or >= 0xb3 and <= 0xba
                    or >= 0xd1 and <= 0xdb or 0xe0 or 0xfe0f or >= 0xfe01 and <= 0xfe05 => 0,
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
