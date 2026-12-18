using System.Collections.Immutable;

namespace Il2Native.Compiler.Tests.ScalarBaseline;

// Module indices follow canonical assembly identity order. Rows are scoped to a module.
internal readonly record struct Definition(int Module, int Row);
internal readonly record struct FieldId(int Module, int Row);
internal readonly record struct StaticField(FieldId Id, Scalar Type, Definition? Initializer = null, bool ReadOnly = false);
internal enum Scalar { Void, Boolean, Char, I8, U8, I16, U16, I32, U32, I64, U64, F32, F64, NativeI64, NativeU64 }
internal static class Scalars
{
    internal static int ByteSize(this Scalar type) => type switch
    {
        Scalar.Boolean or Scalar.I8 or Scalar.U8 => 1,
        Scalar.Char or Scalar.I16 or Scalar.U16 => 2,
        Scalar.I32 or Scalar.U32 or Scalar.F32 => 4,
        Scalar.I64 or Scalar.U64 or Scalar.F64 or Scalar.NativeI64 or Scalar.NativeU64 => 8,
        _ => throw new InvalidOperationException("No storage size for void")
    };
    internal static bool IsFloat(this Scalar type) => type is Scalar.F32 or Scalar.F64;
    internal static Scalar StackType(this Scalar type) => type switch
    {
        Scalar.Boolean or Scalar.Char or Scalar.I8 or Scalar.U8 or Scalar.I16 or Scalar.U16 or Scalar.U32 => Scalar.I32,
        Scalar.U64 or Scalar.NativeI64 or Scalar.NativeU64 => Scalar.I64, _ => type
    };
}
internal sealed record Signature(Scalar Result, ImmutableArray<Scalar> Parameters);
internal enum Op { Wrap, Extend, ExtendUnsigned, Parameter, Constant, Call, LoadStatic, StoreStatic, Add, Subtract, Multiply,
    Divide, DivideUnsigned, Remainder, RemainderUnsigned,
    CheckedAdd, CheckedAddUnsigned, CheckedMultiply, CheckedMultiplyUnsigned,
    CheckedSubtract, CheckedSubtractUnsigned,
    CheckedConvert, CheckedConvertUnsignedSource,
    LoadIndirect, StoreIndirect, Copy, StackAllocate,
    FloatDivide, FloatConvert, FloatConvertUnsigned, TruncateSigned, TruncateUnsigned,
    TruncateI8, TruncateU8, TruncateI16, TruncateU16,
    And, Or, Xor, ShiftLeft, ShiftRight, ShiftRightUnsigned, Negate, Complement,
    SignedByte, UnsignedByte, SignedShort, UnsignedShort,
    Equal, NotEqual, Less, LessUnsigned, Greater, GreaterUnsigned, AtLeast, AtLeastUnsigned, AtMost, AtMostUnsigned }

// A non-void row defines one typed SSA value. Operands name earlier rows in the same template.
internal readonly record struct Operation(Op Kind, int Offset, int Left = -1, int Right = -1,
    long Constant = 0, Definition Callee = default, Scalar Type = Scalar.I32, StaticField Field = default,
    Scalar StorageType = Scalar.Void);
// Successors receive the same outgoing frame, ordered by argument, local, then stack bottom to top.
// A negative Taken denotes return. For switches Taken is the default successor and the
// CaseCount entries immediately preceding Frame are block IDs in selector order.
internal readonly record struct Block(int Offset, int First, int Parameters, int End,
    int Value, int Taken, int Other, int Frame, int CaseCount);
internal sealed record Template(Definition Id, Signature Signature, ImmutableArray<Operation> Operations,
    ImmutableArray<int> Operands, ImmutableArray<Block> Blocks, bool IsInitializer = false);
internal readonly record struct Export(string Name, Definition Method);

internal static class Scan
{
    internal static FrozenProgram From(IEnumerable<Export> roots, Func<Definition, Template> import,
        AddressWidth width = AddressWidth.Bits32)
    {
        var exports = roots.OrderBy(root => root.Name, StringComparer.Ordinal).ToImmutableArray();
        if (exports.IsEmpty) throw new NotSupportedException("No entry point or named exports");
        var known = new HashSet<Definition>();
        var pending = new Queue<Definition>();
        var bodies = new List<Template>();
        string? previous = null;
        foreach (var root in exports)
        {
            if (root.Name == previous) throw new BadImageFormatException($"Duplicate export '{root.Name}'");
            previous = root.Name;
            if (known.Add(root.Method)) pending.Enqueue(root.Method);
        }
        while (pending.TryDequeue(out var id))
        {
            var body = import(id);
            if (body.Id != id) throw new InvalidOperationException($"Importer returned {body.Id} for {id}");
            bodies.Add(body);
            foreach (var op in body.Operations)
                if (op.Kind == Op.Call && known.Add(op.Callee))
                    pending.Enqueue(op.Callee);
        }
        return FrozenProgram.Create(exports, bodies, width);
    }
}
