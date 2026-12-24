using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Which functions of the WGSL library a kernel needs.

/// <summary>What the library has, in its order. The names are those in WGSL, without underscores.</summary>
public enum LibraryPart
{
    NarrowAt, HashWord, IsSampled, NextOfSet, BitAt, WideAt, ByteAt, Widen, Add64, Sub64, Mul32, Mul64, Shl64, Shr64, Sar64, Rotl32, Rotl64, Ltu64, Lts64, Clz64, Ctz64, Quotient, Div32, HalfQuotient, Divu64, NegateIf, Divs64,
    AddSatI32, SubSatI32, AddSatU32, SubSatU32, LimitI64, AddSatI64, SubSatI64, AddSatU64, SubSatU64, Leb, LebUnsigned, LebSigned, StickyShr64, IsNan64, IsInf64, IsZero64, Quiet64, Unpacked, Unpack64, Pack64,
    AddF64, SubF64, MulF64, DivF64, NextDigit, EqF64, OrderF64, LtF64, LeF64, F64FromU64, F64FromI64, WholeF64, U64FromF64, I64FromF64, I32FromF64, U32FromF64, F64FromF32, Pack32, F32FromF64, F32FromU64, F32FromI64,

    /// <summary>Nothing of it.</summary>
    None,
}

/// <param name="Shared">The same for kernels in which threads work with what others change.</param>
/// <param name="Needs">What it calls itself.</param>
[Table] public readonly partial record struct LibraryText(LibraryPart Part, Range<byte> Text, Range<byte> Shared, Range<LibraryNeed> Needs);

[Table] public readonly partial record struct LibraryNeed(Ref<LibraryText> Of);

/// <summary>That a line of a kernel calls something of the library.</summary>
[Fact(Combine.Any)] public readonly partial record struct Calls(Ref<CardKernel> Kernel, LibraryPart Part);

/// <summary>That a kernel needs something of the library, itself or through what it calls.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsText(Ref<CardKernel> Kernel, Ref<LibraryText> Text);

[Stage(Reads = [typeof(CardKernel), typeof(Instruction), typeof(Operand), typeof(LibraryText), typeof(LibraryNeed)], Rules = [typeof(Needing)])]
public static class WgslUses
{
    // A line calls at most three functions.

    [Rule]
    static Facts<Calls> First(Table<CardKernel> kernels) =>
        from kernel in kernels.Rows from line in kernel.Lines.Rows let part = Main(line) where part != LibraryPart.None select new Calls(kernel, part);

    [Rule]
    static Facts<Calls> Before(Table<CardKernel> kernels) =>
        from kernel in kernels.Rows from line in kernel.Lines.Rows let part = ForOperands(line) where part != LibraryPart.None select new Calls(kernel, part);

    [Rule]
    static Facts<Calls> After(Table<CardKernel> kernels) =>
        from kernel in kernels.Rows from line in kernel.Lines.Rows where line.Do == Act.Binary && KindOf(line) == Primitive.F32 && line.Kind == Primitive.F32 select new Calls(kernel, LibraryPart.F32FromF64);

    static Primitive KindOf(Ref<Instruction> line) => line.Operands.At(0) is { } operand ? operand.Kind : Primitive.Bool;

    static Primitive SecondKind(Ref<Instruction> line) => line.Operands.At(1) is { } operand ? operand.Kind : Primitive.Bool;

    static bool IsWide(Primitive kind) => kind is Primitive.I64 or Primitive.U64 or Primitive.F64;

    static bool IsWidened(Primitive kind) => kind is Primitive.I8 or Primitive.I16 or Primitive.I32;

    /// <summary>What turns an operand into something with 64 bits.</summary>
    static LibraryPart ForOperands(Ref<Instruction> line) => line.Do switch
    {
        Act.Binary when KindOf(line) == Primitive.F32 => LibraryPart.F64FromF32,
        Act.Convert when IsWidened(KindOf(line)) && (IsWide(line.Kind) || line.Kind == Primitive.F32) => LibraryPart.Widen,
        Act.Store when line.B == 1 && IsWidened(SecondKind(line)) => LibraryPart.Widen,
        Act.AddLow or Act.AddHigh when IsWidened(SecondKind(line)) => LibraryPart.Widen,
        _ => LibraryPart.None,
    };

    static LibraryPart Main(Ref<Instruction> line) => line.Do switch
    {
        Act.Load => line.B == 0 ? LibraryPart.None : line.From == Primitive.I64 ? LibraryPart.WideAt : line.From == Primitive.U8 ? LibraryPart.ByteAt : LibraryPart.NarrowAt,
        Act.HasBit => LibraryPart.BitAt,
        Act.IsSampled => LibraryPart.IsSampled,
        Act.Hash => LibraryPart.HashWord,
        Act.OverSet => LibraryPart.NextOfSet,
        Act.Leb => line.A == 1 ? LibraryPart.LebSigned : LibraryPart.LebUnsigned,
        Act.SumOpen => IsWide(line.Kind) ? LibraryPart.Add64 : LibraryPart.None,
        Act.Unary => OfUnary((UnaryKind)line.A, line.Kind, KindOf(line)),
        Act.Binary => OfBinary((BinaryKind)line.A, KindOf(line)),
        Act.Convert => OfConvert(KindOf(line), line.Kind),
        _ => LibraryPart.None,
    };

    static LibraryPart OfUnary(UnaryKind kind, Primitive result, Primitive from) => kind switch
    {
        UnaryKind.Negate => result is Primitive.I64 or Primitive.U64 ? LibraryPart.Sub64 : LibraryPart.None,
        UnaryKind.LeadingZeros => IsWide(from) ? LibraryPart.Clz64 : LibraryPart.None,
        UnaryKind.TrailingZeros => IsWide(from) ? LibraryPart.Ctz64 : LibraryPart.None,
        _ => LibraryPart.None,
    };

    static LibraryPart OfBinary(BinaryKind kind, Primitive type) => type switch
    {
        Primitive.Bool => LibraryPart.None,
        Primitive.F32 or Primitive.F64 => kind switch
        {
            BinaryKind.Equal or BinaryKind.NotEqual => LibraryPart.EqF64,
            BinaryKind.Less or BinaryKind.Greater => LibraryPart.LtF64,
            BinaryKind.LessOrEqual or BinaryKind.GreaterOrEqual => LibraryPart.LeF64,
            BinaryKind.Add => LibraryPart.AddF64,
            BinaryKind.Subtract => LibraryPart.SubF64,
            BinaryKind.Multiply => LibraryPart.MulF64,
            _ => LibraryPart.DivF64,
        },
        Primitive.I64 or Primitive.U64 => OfWide(kind, type == Primitive.I64),
        _ => kind switch
        {
            BinaryKind.RotateLeft or BinaryKind.RotateRight => LibraryPart.Rotl32,
            BinaryKind.AddSaturating => type == Primitive.I32 ? LibraryPart.AddSatI32 : type == Primitive.U32 ? LibraryPart.AddSatU32 : LibraryPart.None,
            BinaryKind.SubtractSaturating => type == Primitive.I32 ? LibraryPart.SubSatI32 : type == Primitive.U32 ? LibraryPart.SubSatU32 : LibraryPart.None,
            _ => LibraryPart.None,
        },
    };

    static LibraryPart OfWide(BinaryKind kind, bool isSigned) => kind switch
    {
        BinaryKind.Less or BinaryKind.LessOrEqual or BinaryKind.Greater or BinaryKind.GreaterOrEqual or BinaryKind.Min or BinaryKind.Max => isSigned ? LibraryPart.Lts64 : LibraryPart.Ltu64,
        BinaryKind.Add => LibraryPart.Add64,
        BinaryKind.Subtract => LibraryPart.Sub64,
        BinaryKind.Multiply => LibraryPart.Mul64,
        BinaryKind.Divide or BinaryKind.Remainder => isSigned ? LibraryPart.Divs64 : LibraryPart.Divu64,
        BinaryKind.AddSaturating => isSigned ? LibraryPart.AddSatI64 : LibraryPart.AddSatU64,
        BinaryKind.SubtractSaturating => isSigned ? LibraryPart.SubSatI64 : LibraryPart.SubSatU64,
        BinaryKind.ShiftLeft => LibraryPart.Shl64,
        BinaryKind.ShiftRight => isSigned ? LibraryPart.Sar64 : LibraryPart.Shr64,
        BinaryKind.ShiftRightUnsigned => LibraryPart.Shr64,
        BinaryKind.RotateLeft or BinaryKind.RotateRight => LibraryPart.Rotl64,
        _ => LibraryPart.None,
    };

    static LibraryPart OfConvert(Primitive from, Primitive to) => from switch
    {
        Primitive.F32 => LibraryPart.F64FromF32,
        Primitive.F64 => to switch
        {
            Primitive.F32 => LibraryPart.F32FromF64,
            Primitive.I64 => LibraryPart.I64FromF64,
            Primitive.U64 => LibraryPart.U64FromF64,
            Primitive.U32 => LibraryPart.U32FromF64,
            _ => LibraryPart.I32FromF64,
        },
        _ => to == Primitive.F32 ? (from is Primitive.I8 or Primitive.I16 or Primitive.I32 or Primitive.I64 ? LibraryPart.F32FromI64 : LibraryPart.F32FromU64)
            : to == Primitive.F64 ? (from is Primitive.I8 or Primitive.I16 or Primitive.I32 or Primitive.I64 ? LibraryPart.F64FromI64 : LibraryPart.F64FromU64)
            : LibraryPart.None,
    };
}

[Repeat(BoundedBy = "how the library's functions call each other")]
static class Needing
{
    [Rule]
    static Facts<NeedsText> Itself(Table<Calls> calls, Table<LibraryText> texts) =>
        from call in calls join text in texts.Rows on call.Part equals text.Part select new NeedsText(call.Kernel, text);

    [Rule] static Facts<NeedsText> Further(Table<NeedsText> needs) => from need in needs from other in need.Text.Needs.Rows select new NeedsText(need.Kernel, other.Of);
}
