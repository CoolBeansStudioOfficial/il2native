using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Il2Native.Compiler.Tests.ScalarBaseline;

internal sealed class FrozenProgram
{
    internal AddressWidth Width { get; }
    internal ImmutableArray<Export> Exports { get; }
    internal ImmutableArray<Template> Bodies { get; }
    internal FrozenDictionary<Definition, int> MethodIds { get; }
    internal ImmutableArray<StaticField> Statics { get; }

    private FrozenProgram(ImmutableArray<Export> exports, ImmutableArray<Template> bodies, AddressWidth width)
    {
        Width = width;
        Exports = exports;
        Bodies = bodies;
        MethodIds = bodies.Select((body, index) => (body.Id, index))
            .ToFrozenDictionary(pair => pair.Id, pair => pair.index);
        var fields = new Dictionary<FieldId, StaticField>();
        foreach (var body in bodies)
        foreach (var operation in body.Operations)
        {
            if (operation.Kind is not (Op.LoadStatic or Op.StoreStatic)) continue;
            var field = operation.Field;
            if (field.Id.Row <= 0 || field.Type == Scalar.Void ||
                (!fields.TryAdd(field.Id, field) && fields[field.Id] != field))
                throw new InvalidOperationException($"Invalid static field {field} at {body.Id} IL_{operation.Offset:X4}");
        }
        Statics = [.. fields.Values.OrderBy(f => f.Id.Module).ThenBy(f => f.Id.Row)];
    }

    internal static FrozenProgram Create(ImmutableArray<Export> exports, IEnumerable<Template> templates,
        AddressWidth width = AddressWidth.Bits32)
    {
        var program = new FrozenProgram(exports,
            [.. templates.OrderBy(body => body.Id.Module).ThenBy(body => body.Id.Row)], width);
        foreach (var export in exports)
            if (!program.MethodIds.ContainsKey(export.Method))
                throw new InvalidOperationException($"Export '{export.Name}' has no body for {export.Method}");
            else if (program.Bodies[program.MethodIds[export.Method]].IsInitializer)
                throw new InvalidOperationException("Type initializer cannot be an export");
        foreach (var body in program.Bodies) program.Verify(body);
        return program;
    }

    private void Verify(Template body)
    {
        int offset = 0;
        InvalidOperationException Invalid(string reason) =>
            new($"Freeze failed for {body.Id} at IL_{offset:X4}: {reason}");
        if (body.Blocks.IsEmpty) throw Invalid("Missing entry block");
        if (body.IsInitializer && (body.Signature.Result != Scalar.Void || !body.Signature.Parameters.IsEmpty))
            throw Invalid("Invalid type initializer signature");
        int next = 0;
        foreach (var block in body.Blocks)
        {
            offset = block.Offset;
            if (block.First != next || block.Parameters < body.Signature.Parameters.Length ||
                block.End > body.Operations.Length || block.End - next < block.Parameters)
                throw Invalid("Invalid block range");
            next = block.End;
            Scalar Read(int value, int limit)
            {
                if (value < block.First || value >= limit || body.Operations[value].Type == Scalar.Void)
                    throw Invalid($"Unavailable SSA value {value}");
                return body.Operations[value].Type;
            }
            void Range(int start, int count)
            {
                if (start < 0 || count < 0 || start > body.Operands.Length - count)
                    throw Invalid("Operand range outside template");
            }
            for (int i = block.First; i < block.End; i++)
            {
                var op = body.Operations[i];
                offset = op.Offset;
                if (op.Type is not (Scalar.I32 or Scalar.I64 or Scalar.F32 or Scalar.F64) &&
                    !(op.Kind is Op.Call or Op.StoreStatic or Op.StoreIndirect && op.Type == Scalar.Void))
                    throw Invalid("Invalid evaluation stack type");
                if ((op.Kind == Op.Parameter) != (i < block.First + block.Parameters))
                    throw Invalid("Block parameters must precede instructions");
                if (op.Kind == Op.Parameter)
                {
                    int slot = i - block.First;
                    if (op.Type == Scalar.Void || (slot < body.Signature.Parameters.Length &&
                        op.Type != body.Signature.Parameters[slot].StackType()))
                        throw Invalid("Invalid parameter type");
                    continue;
                }
                if (op.Kind == Op.Constant) continue;
                if (op.Kind is Op.LoadIndirect or Op.StoreIndirect)
                {
                    if (Read(op.Left, i) != (Width == AddressWidth.Bits64 ? Scalar.I64 : Scalar.I32))
                        throw Invalid("Indirect address has wrong width");
                    if (op.StorageType is < Scalar.I8 or > Scalar.F64)
                        throw Invalid("Invalid indirect storage type");
                    if (op.Kind == Op.StoreIndirect
                        ? op.Type != Scalar.Void || Read(op.Right, i) != op.StorageType.StackType()
                        : op.Right != -1 || op.Type != op.StorageType.StackType())
                        throw Invalid("Indirect value type mismatch");
                    continue;
                }
                if (op.Kind is Op.LoadStatic or Op.StoreStatic)
                {
                    if (op.Field.Initializer is { } initializer &&
                        (!MethodIds.TryGetValue(initializer, out int index) || !Bodies[index].IsInitializer))
                        throw Invalid("Missing static field initializer");
                    if (op.Kind == Op.StoreStatic && op.Field.ReadOnly && op.Field.Initializer != body.Id)
                        throw Invalid("Readonly store outside declaring initializer");
                    if (op.Kind == Op.StoreStatic && op.Type != Scalar.Void) throw Invalid("Static store returns a value");
                    var actual = op.Kind == Op.LoadStatic ? op.Type : Read(op.Left, i);
                    if (actual != op.Field.Type.StackType()) throw Invalid("Static field type mismatch");
                    continue;
                }
                if (op.Kind == Op.Call)
                {
                    if (!MethodIds.TryGetValue(op.Callee, out int target))
                        throw Invalid($"Direct call has no declared body for {op.Callee}");
                    var signature = Bodies[target].Signature;
                    Range(op.Left, op.Right);
                    if (op.Right != signature.Parameters.Length || op.Type != signature.Result.StackType())
                        throw Invalid("Call signature mismatch");
                    for (int j = 0; j < op.Right; j++)
                        if (Read(body.Operands[op.Left + j], i) != signature.Parameters[j].StackType())
                            throw Invalid($"Call argument {j} has wrong type");
                    continue;
                }
                var left = Read(op.Left, i);
                var expected = op.Kind switch
                {
                    Op.Copy => left,
                    Op.StackAllocate when left == (Width == AddressWidth.Bits64 ? Scalar.I64 : Scalar.I32)
                        && op.Right == -1 => left,
                    Op.Wrap when left == Scalar.I64 => Scalar.I32,
                    Op.Extend or Op.ExtendUnsigned when left == Scalar.I32 => Scalar.I64,
                    Op.FloatConvert when op.Type.IsFloat() && op.Type != left => op.Type,
                    Op.FloatConvertUnsigned when op.Type.IsFloat() && !left.IsFloat() => op.Type,
                    Op.CheckedConvert or Op.CheckedConvertUnsignedSource
                        when (op.Kind == Op.CheckedConvert || !left.IsFloat()) &&
                            op.StorageType is >= Scalar.I8 and <= Scalar.U64 => op.StorageType.StackType(),
                    Op.TruncateSigned or Op.TruncateUnsigned when left.IsFloat() && !op.Type.IsFloat() => op.Type,
                    Op.TruncateI8 or Op.TruncateU8 or Op.TruncateI16 or Op.TruncateU16 when left.IsFloat() => Scalar.I32,
                    Op.FloatDivide when left.IsFloat() && Read(op.Right, i) == left => left,
                    Op.Negate => left,
                    Op.Complement when !left.IsFloat() => left,
                    Op.SignedByte or Op.UnsignedByte or Op.SignedShort or Op.UnsignedShort when !left.IsFloat() => Scalar.I32,
                    Op.ShiftLeft or Op.ShiftRight or Op.ShiftRightUnsigned
                        when !left.IsFloat() && Read(op.Right, i) == Scalar.I32 => left,
                    Op.Add or Op.Subtract or Op.Multiply when Read(op.Right, i) == left => left,
                    Op.Divide or Op.DivideUnsigned or Op.Remainder or Op.RemainderUnsigned
                        or Op.CheckedAdd or Op.CheckedAddUnsigned or Op.CheckedMultiply or Op.CheckedMultiplyUnsigned
                        or Op.CheckedSubtract or Op.CheckedSubtractUnsigned
                        when !left.IsFloat() && Read(op.Right, i) == left => left,
                    Op.And or Op.Or or Op.Xor when !left.IsFloat() && Read(op.Right, i) == left => left,
                    Op.Equal or Op.NotEqual or Op.Less or Op.LessUnsigned or Op.Greater or Op.GreaterUnsigned
                        or Op.AtLeast or Op.AtLeastUnsigned or Op.AtMost or Op.AtMostUnsigned
                        when Read(op.Right, i) == left => Scalar.I32,
                    _ => throw Invalid($"Invalid operands for {op.Kind}")
                };
                if (op.Type != expected) throw Invalid($"Wrong result type for {op.Kind}");
            }
            offset = block.Offset;
            void Edge(int target)
            {
                if ((uint)target >= (uint)body.Blocks.Length) throw Invalid("Missing successor");
                var dest = body.Blocks[target];
                if (dest.First < 0 || dest.Parameters < 0 || dest.First > body.Operations.Length - dest.Parameters)
                    throw Invalid("Invalid successor parameters");
                Range(block.Frame, dest.Parameters);
                for (int j = 0; j < dest.Parameters; j++)
                    if (Read(body.Operands[block.Frame + j], block.End) != body.Operations[dest.First + j].Type)
                        throw Invalid($"Type mismatch on edge to block {target}, slot {j}");
            }
            var result = block.Value < 0 ? Scalar.Void : Read(block.Value, block.End);
            if (block.Taken < 0)
            {
                if (result != body.Signature.Result.StackType()) throw Invalid("Return type mismatch");
                continue;
            }
            Edge(block.Taken);
            if (block.Other >= 0)
            {
                if (result == Scalar.Void) throw Invalid("Missing branch condition");
                Edge(block.Other);
            }
            if (block.CaseCount > 0 && result != Scalar.I32) throw Invalid("Missing i32 switch selector");
            Range(block.Frame - block.CaseCount, block.CaseCount);
            foreach (int target in body.Operands.AsSpan(block.Frame - block.CaseCount, block.CaseCount)) Edge(target);
        }
        if (next != body.Operations.Length) throw Invalid("Operations outside blocks");
    }
}
