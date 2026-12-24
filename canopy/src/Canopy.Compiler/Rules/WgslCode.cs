using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The kernels of the WebGPU back end, as WGSL over one heap of words.

/// <param name="IsShared">Whether threads work with what others change. Then all that it does with the heap is atomic.</param>
/// <param name="Slots">Where the state says where columns begin.</param>
[Table] public readonly partial record struct CardKernel(Range<Instruction> Lines, bool IsShared, int Slots);

/// <summary>What a kernel is made of, in this order: what it is given, what it needs of the library, and its own lines.</summary>
[Fact(Combine.Any)] public readonly partial record struct CardPiece(Ref<CardKernel> Kernel, Ref<LibraryText>? Library, Ref<Instruction>? Line);

[Fact(Combine.Sum)] public readonly partial record struct KernelSize(Ref<CardKernel> Kernel, long Bytes);

[Stage(Reads = [typeof(CardKernel), typeof(Instruction), typeof(Operand), typeof(LibraryText), typeof(NeedsText), typeof(byte)])]
public static class WgslCode
{
    [Rule]
    static Facts<CardPiece> Given(Table<CardKernel> kernels) => from kernel in kernels.Rows select new CardPiece(kernel, null, null);

    [Rule] static Facts<CardPiece> Libraries(Table<NeedsText> needs) => from need in needs select new CardPiece(need.Kernel, need.Text, null);

    [Rule] static Facts<CardPiece> Lines(Table<CardKernel> kernels) => from kernel in kernels.Rows from line in kernel.Lines.Rows select new CardPiece(kernel, null, line);

    [Rule] static Facts<KernelSize> Sizes(Table<CardPiece> pieces) => from piece in pieces.Rows select new KernelSize(piece.Kernel, Text(piece).Size);

    [Rule] static Bytes Kernels(Table<CardPiece> pieces) => (from piece in pieces.Rows orderby piece.Kernel, Part(piece), piece select piece).WriteBytes(piece => Text(piece));

    static int Part(Ref<CardPiece> piece) => piece.Line is not null ? 2 : piece.Library is not null ? 1 : 0;

    static Write Text(Ref<CardPiece> piece) =>
        piece.Line is { } line ? Code(line, piece.Kernel.IsShared)
        : piece.Library is { } text ? Write.Bytes(piece.Kernel.IsShared ? text.Shared : text.Text)
        : Write.Text("@group(0) @binding(0) var<storage, read_write> heap: array<") + (piece.Kernel.IsShared ? Write.Text("atomic<u32>") : Write.Text("u32"))
            + Write.Text(">;\n@group(0) @binding(1) var<storage, read_write> state: array<u32>;\nconst slots = ") + Number(piece.Kernel.Slots) + Write.Text("u;\n");

    static bool IsStatement(Act act) => act is >= Act.Forever and <= Act.Continue;

    static bool IsValue(Act act) => act is Act.Copy or >= Act.Load and <= Act.Leb and not Act.Await or Act.Narrow;

    static bool IsPiece(Act act) => act is >= Act.Has and <= Act.OverSet or >= Act.Put and <= Act.EndOfLine;

    static Write Code(Ref<Instruction> line, bool isShared) =>
        IsStatement(line.Do) ? Texts.Indent(line.Depth) + Statement(line) + Write.Text("\n")
        : IsValue(line.Do) ? Texts.Indent(line.Depth) + Write.Text("let ") + Write.Bytes(line.Result) + Write.Text(" = ") + Value(line, isShared) + Write.Text(";\n")
        : IsPiece(line.Do) ? Piece(line, isShared)
        : line.Do == Act.Store ? Store(line, isShared)
        : line.Do is >= Act.MapFieldOf and <= Act.StoreTotal ? Fold(line)
        : Texts.Indent(line.Depth) + Other(line, isShared) + Write.Text("\n");

    static Write Of(Ref<Instruction> line, int number) => line.Operands.At(number) is { } operand ? Write.Bytes(operand.Text) : Write.Nothing;

    static Write Number(int number) => number < 0 ? Write.Text("-") + Texts.Decimal(-number) : Texts.Decimal(number);

    // Memory. The state says where each column begins and how many words it has.

    static Write PlaceOf(int column) => Write.Text("state[slots + ") + Number(2 * column) + Write.Text("u]");

    static Write SizeOf(int column) => Write.Text("state[slots + ") + Number(2 * column + 1) + Write.Text("u]");

    /// <summary>A row count. Those of a program come after what the state always has.</summary>
    static Write RowsOf(int count) => Write.Text("state[") + Number(16 + count) + Write.Text("]");

    static Write Read(bool isShared) => isShared ? Write.Text("atomicLoad(&heap[") : Write.Text("heap[");

    static Write EndOfRead(bool isShared) => isShared ? Write.Text("])") : Write.Text("]");

    static Write StoreAt(bool isShared) => isShared ? Write.Text("atomicStore(&heap[") : Write.Text("heap[");

    static Write StoreValue(bool isShared) => isShared ? Write.Text("], ") : Write.Text("] = ");

    static Write EndOfStore(bool isShared) => isShared ? Write.Text(");") : Write.Text(";");

    /// <summary>What a kernel calls the beginning of a column. A function has no name for it.</summary>
    static Write Place(Ref<Instruction> line) => line.B == 2 ? PlaceOf(line.A) : Column(line.A);

    static Write Size(Ref<Instruction> line) => line.B == 2 ? SizeOf(line.A) : Write.Text("n") + Number(line.A);

    static Write Column(int column) => Write.Text("c") + Number(column);

    /// <summary>The place of a row in a column of words.</summary>
    static Write Row(Ref<Instruction> line, int operand) => Column(line.A) + Write.Text(" + bitcast<u32>(") + Of(line, operand) + Write.Text(")");

    // Kinds. Points float as their bits, because devices round and flush them as they like.

    static bool IsWide(Primitive kind) => kind is Primitive.I64 or Primitive.U64 or Primitive.F64;

    static bool IsSigned(Primitive kind) => kind is Primitive.I8 or Primitive.I16 or Primitive.I32 or Primitive.I64;

    static Write Type(Primitive kind) => kind switch
    {
        Primitive.Bool => Write.Text("bool"),
        Primitive.I8 or Primitive.I16 or Primitive.I32 => Write.Text("i32"),
        Primitive.I64 or Primitive.U64 or Primitive.F64 => Write.Text("vec2<u32>"),
        _ => Write.Text("u32"),
    };

    static Primitive KindOf(Ref<Instruction> line, int number) => line.Operands.At(number) is { } operand ? operand.Kind : Primitive.Bool;

    /// <summary>The word that stands for a value.</summary>
    static Write Word(Ref<Instruction> line, int number) => KindOf(line, number) switch
    {
        Primitive.Bool => Write.Text("select(0u, 1u, ") + Of(line, number) + Write.Text(")"),
        Primitive.I64 or Primitive.U64 or Primitive.F64 => Of(line, number) + Write.Text(".x"),
        Primitive.I8 or Primitive.I16 or Primitive.I32 => Write.Text("bitcast<u32>(") + Of(line, number) + Write.Text(")"),
        _ => Of(line, number),
    };

    /// <summary>A value with 64 bits.</summary>
    static Write Wide(Ref<Instruction> line, int number) =>
        IsWide(KindOf(line, number)) ? Of(line, number)
        : IsSigned(KindOf(line, number)) ? Write.Text("widen(") + Of(line, number) + Write.Text(")")
        : Write.Text("vec2<u32>(") + Word(line, number) + Write.Text(", 0u)");

    // The low bits of a word as a small number come between these.

    static Write BeforeFitted(Primitive kind) => kind switch
    {
        Primitive.I8 or Primitive.I16 => Write.Text("extractBits(bitcast<i32>("),
        Primitive.I32 => Write.Text("bitcast<i32>("),
        Primitive.U8 or Primitive.U16 => Write.Text("("),
        _ => Write.Nothing,
    };

    static Write AfterFitted(Primitive kind) => kind switch
    {
        Primitive.Bool => Write.Text(" != 0u"),
        Primitive.I8 => Write.Text("), 0u, 8u)"),
        Primitive.I16 => Write.Text("), 0u, 16u)"),
        Primitive.I32 => Write.Text(")"),
        Primitive.U8 => Write.Text(" & 255u)"),
        Primitive.U16 => Write.Text(" & 65535u)"),
        _ => Write.Nothing,
    };

    static Write Statement(Ref<Instruction> line) => line.Do switch
    {
        Act.Forever => Write.Text("loop {"),
        Act.OverCount => Write.Text("for (var ") + Of(line, 0) + Write.Text(" = 0i; ") + Of(line, 0) + Write.Text(" < ") + Of(line, 1) + Write.Text("i; ") + Of(line, 0) + Write.Text("++) {"),
        _ => CpuCode.Statement(line),
    };

    // Values.

    static Write Value(Ref<Instruction> line, bool isShared) => line.Do switch
    {
        Act.Load => Load(line, isShared),
        Act.RowCount => Write.Text("bitcast<i32>(") + RowsOf(line.A) + Write.Text(")"),
        Act.Choose => Write.Text("select(") + Of(line, 2) + Write.Text(", ") + Of(line, 1) + Write.Text(", ") + Of(line, 0) + Write.Text(")"),
        Act.Unary => Unary(line, (UnaryKind)line.A),
        Act.Binary => Binary(line, (BinaryKind)line.A),
        Act.Convert => Convert(line),
        Act.Word => OrderedWord(line),
        Act.HasBit => Write.Text("bit_at(") + Place(line) + Write.Text(", ") + Size(line) + Write.Text(", ") + Of(line, 0) + Write.Text(")"),
        Act.TakeOne => Write.Text("bitcast<i32>(atomicSub(&heap[") + Row(line, 0) + Write.Text("], 1u))"),
        Act.IsSampled => Write.Text("is_sampled(") + Of(line, 0) + Write.Text(")"),
        Act.LoadArray => Of(line, 0) + Write.Text("[") + Of(line, 1) + Write.Text("]"),
        Act.Leb => (line.A == 1 ? Write.Text("leb_signed(") : Write.Text("leb_unsigned(")) + Of(line, 0) + Write.Text(")"),
        Act.Narrow => BeforeFitted(line.Kind) + Of(line, 0) + Write.Text(".x") + AfterFitted(line.Kind),
        _ => Of(line, 0),
    };

    /// <summary>A row of a column. One that may be missing goes through a function that looks whether it is there.</summary>
    static Write Load(Ref<Instruction> line, bool isShared) =>
        line.From == Primitive.I64
            ? line.B == 0
                ? Write.Text("vec2<u32>(") + Read(isShared) + Column(line.A) + Write.Text(" + 2u * bitcast<u32>(") + Of(line, 0) + Write.Text(")") + EndOfRead(isShared) + Write.Text(", ")
                    + Read(isShared) + Column(line.A) + Write.Text(" + 2u * bitcast<u32>(") + Of(line, 0) + Write.Text(") + 1u") + EndOfRead(isShared) + Write.Text(")")
                : Write.Text("wide_at(") + Place(line) + Write.Text(", ") + Size(line) + Write.Text(", ") + Of(line, 0) + Write.Text(")")
            : (IsSigned(line.Kind) ? Write.Text("bitcast<i32>(") : Write.Nothing)
                + (line.B > 0 ? (line.From == Primitive.U8 ? Write.Text("byte_at(") : Write.Text("narrow_at(")) + Place(line) + Write.Text(", ") + Size(line) + Write.Text(", ") + Of(line, 0) + Write.Text(")")
                    : line.From == Primitive.U8 ? Write.Text("((") + Read(isShared) + Row(line, 0) + Write.Text(" / 4u") + EndOfRead(isShared) + Write.Text(" >> (8u * (bitcast<u32>(") + Of(line, 0) + Write.Text(") & 3u))) & 255u)")
                    : Read(isShared) + Row(line, 0) + EndOfRead(isShared))
                + (line.Kind == Primitive.Bool ? Write.Text(" != 0u") : IsSigned(line.Kind) ? Write.Text(")") : Write.Nothing);

    static Write Unary(Ref<Instruction> line, UnaryKind kind) => kind switch
    {
        UnaryKind.Not => Write.Text("!") + Of(line, 0),
        UnaryKind.Negate => line.Kind switch
        {
            Primitive.F32 => Write.Text("(") + Of(line, 0) + Write.Text(" ^ 0x80000000u)"),
            Primitive.F64 => Write.Text("(") + Of(line, 0) + Write.Text(" ^ vec2<u32>(0u, 0x80000000u))"),
            Primitive.I64 or Primitive.U64 => Write.Text("sub64(vec2<u32>(0u, 0u), ") + Of(line, 0) + Write.Text(")"),
            _ => BeforeFitted(line.Kind) + Write.Text("(0u - ") + Word(line, 0) + Write.Text(")") + AfterFitted(line.Kind),
        },
        UnaryKind.Complement => IsWide(line.Kind) ? Write.Text("(~") + Of(line, 0) + Write.Text(")")
            : BeforeFitted(line.Kind) + Write.Text("(~") + Word(line, 0) + Write.Text(")") + AfterFitted(line.Kind),
        UnaryKind.PopCount => IsWide(KindOf(line, 0)) ? Write.Text("bitcast<i32>(countOneBits(") + Of(line, 0) + Write.Text(".x) + countOneBits(") + Of(line, 0) + Write.Text(".y))")
            : Write.Text("bitcast<i32>(countOneBits(") + Word(line, 0) + Write.Text("))"),
        UnaryKind.LeadingZeros => IsWide(KindOf(line, 0)) ? Write.Text("bitcast<i32>(clz64(") + Of(line, 0) + Write.Text("))") : Write.Text("bitcast<i32>(countLeadingZeros(") + Word(line, 0) + Write.Text("))"),
        _ => IsWide(KindOf(line, 0)) ? Write.Text("bitcast<i32>(ctz64(") + Of(line, 0) + Write.Text("))") : Write.Text("bitcast<i32>(countTrailingZeros(") + Word(line, 0) + Write.Text("))"),
    };

    static bool IsShift(BinaryKind kind) => kind is >= BinaryKind.ShiftLeft and <= BinaryKind.RotateRight;

    static Write Binary(Ref<Instruction> line, BinaryKind kind) => KindOf(line, 0) switch
    {
        Primitive.Bool => Of(line, 0) + (kind == BinaryKind.Equal ? Write.Text(" == ") : kind == BinaryKind.And ? Write.Text(" && ") : kind == BinaryKind.Or ? Write.Text(" || ") : Write.Text(" != ")) + Of(line, 1),
        Primitive.F32 => Floating(line, kind, true),
        Primitive.F64 => Floating(line, kind, false),
        Primitive.I64 or Primitive.U64 => IsShift(kind) ? WideShift(line, kind) : WideBinary(line, kind, KindOf(line, 0) == Primitive.I64),
        _ => IsShift(kind) ? Shift(line, kind) : NarrowBinary(line, kind),
    };

    static Write Both(Ref<Instruction> line, int first, int second) => Of(line, first) + Write.Text(", ") + Of(line, second) + Write.Text(")");

    static Write Below(Ref<Instruction> line, int first, int second, bool isSigned) => (isSigned ? Write.Text("lts64(") : Write.Text("ltu64(")) + Both(line, first, second);

    static Write WideBinary(Ref<Instruction> line, BinaryKind kind, bool isSigned) => kind switch
    {
        BinaryKind.Equal => Write.Text("all(") + Of(line, 0) + Write.Text(" == ") + Of(line, 1) + Write.Text(")"),
        BinaryKind.NotEqual => Write.Text("any(") + Of(line, 0) + Write.Text(" != ") + Of(line, 1) + Write.Text(")"),
        BinaryKind.Less => Below(line, 0, 1, isSigned),
        BinaryKind.Greater => Below(line, 1, 0, isSigned),
        BinaryKind.LessOrEqual => Write.Text("!") + Below(line, 1, 0, isSigned),
        BinaryKind.GreaterOrEqual => Write.Text("!") + Below(line, 0, 1, isSigned),
        BinaryKind.And or BinaryKind.Or or BinaryKind.Xor => Write.Text("(") + Of(line, 0) + CpuCode.Between(kind, line.Kind) + Of(line, 1) + Write.Text(")"),
        BinaryKind.Add => Write.Text("add64(") + Both(line, 0, 1),
        BinaryKind.Subtract => Write.Text("sub64(") + Both(line, 0, 1),
        BinaryKind.Multiply => Write.Text("mul64(") + Both(line, 0, 1),
        BinaryKind.Divide => (isSigned ? Write.Text("divs64(") : Write.Text("divu64(")) + Both(line, 0, 1) + Write.Text(".quotient"),
        BinaryKind.Remainder => (isSigned ? Write.Text("divs64(") : Write.Text("divu64(")) + Both(line, 0, 1) + Write.Text(".remainder"),
        BinaryKind.Min => Write.Text("select(") + Of(line, 1) + Write.Text(", ") + Of(line, 0) + Write.Text(", ") + Below(line, 0, 1, isSigned) + Write.Text(")"),
        BinaryKind.Max => Write.Text("select(") + Of(line, 0) + Write.Text(", ") + Of(line, 1) + Write.Text(", ") + Below(line, 0, 1, isSigned) + Write.Text(")"),
        BinaryKind.AddSaturating => (isSigned ? Write.Text("add_sat_i64(") : Write.Text("add_sat_u64(")) + Both(line, 0, 1),
        _ => (isSigned ? Write.Text("sub_sat_i64(") : Write.Text("sub_sat_u64(")) + Both(line, 0, 1),
    };

    static bool IsFull(Primitive kind) => kind is Primitive.I32 or Primitive.U32;

    static Write NarrowBinary(Ref<Instruction> line, BinaryKind kind) =>
        line.Kind == Primitive.Bool ? Of(line, 0) + CpuCode.Between(kind, line.Kind) + Of(line, 1)
        : IsFull(KindOf(line, 0)) ? FullBinary(line, kind)
        : BeforeFitted(line.Kind) + (IsSigned(KindOf(line, 0)) ? Write.Text("bitcast<u32>(") + SmallBinary(line, kind) + Write.Text(")") : SmallBinary(line, kind)) + AfterFitted(line.Kind);

    static Write FullBinary(Ref<Instruction> line, BinaryKind kind) => kind switch
    {
        BinaryKind.Min => Write.Text("min(") + Both(line, 0, 1),
        BinaryKind.Max => Write.Text("max(") + Both(line, 0, 1),
        BinaryKind.AddSaturating => (KindOf(line, 0) == Primitive.I32 ? Write.Text("add_sat_i32(") : Write.Text("add_sat_u32(")) + Both(line, 0, 1),
        BinaryKind.SubtractSaturating => (KindOf(line, 0) == Primitive.I32 ? Write.Text("sub_sat_i32(") : Write.Text("sub_sat_u32(")) + Both(line, 0, 1),
        _ => Write.Text("(") + Of(line, 0) + CpuCode.Between(kind, line.Kind) + Of(line, 1) + Write.Text(")"),
    };

    static Write SmallBinary(Ref<Instruction> line, BinaryKind kind) =>
        kind is BinaryKind.AddSaturating or BinaryKind.SubtractSaturating
            ? (IsSigned(KindOf(line, 0)) ? Write.Nothing : Write.Text("bitcast<u32>("))
                + Write.Text("clamp(bitcast<i32>(") + Word(line, 0) + (kind == BinaryKind.AddSaturating ? Write.Text(") + bitcast<i32>(") : Write.Text(") - bitcast<i32>(")) + Word(line, 1)
                + KindOf(line, 0) switch
                {
                    Primitive.I8 => Write.Text("), -128i, 127i)"),
                    Primitive.U8 => Write.Text("), 0i, 255i))"),
                    Primitive.I16 => Write.Text("), -32768i, 32767i)"),
                    _ => Write.Text("), 0i, 65535i))"),
                }
            : FullBinary(line, kind);

    /// <summary>A shift uses the low bits of its count, as .NET does.</summary>
    static Write Shift(Ref<Instruction> line, BinaryKind kind) =>
        BeforeFitted(line.Kind)
        + kind switch
        {
            BinaryKind.ShiftLeft => Write.Text("(") + Word(line, 0) + Write.Text(" << (") + Word(line, 1) + Write.Text(" & 31u))"),
            BinaryKind.ShiftRight when IsSigned(KindOf(line, 0)) => Write.Text("bitcast<u32>(") + Of(line, 0) + Write.Text(" >> (") + Word(line, 1) + Write.Text(" & 31u))"),
            BinaryKind.RotateLeft => Write.Text("rotl32(") + Word(line, 0) + Write.Text(", ") + Word(line, 1) + Write.Text(")"),
            BinaryKind.RotateRight => Write.Text("rotl32(") + Word(line, 0) + Write.Text(", 0u - ") + Word(line, 1) + Write.Text(")"),
            _ => Write.Text("(") + Word(line, 0) + Write.Text(" >> (") + Word(line, 1) + Write.Text(" & 31u))"),
        }
        + AfterFitted(line.Kind);

    static Write WideShift(Ref<Instruction> line, BinaryKind kind) =>
        kind switch
        {
            BinaryKind.ShiftLeft => Write.Text("shl64("),
            BinaryKind.ShiftRight when KindOf(line, 0) == Primitive.I64 => Write.Text("sar64("),
            BinaryKind.RotateLeft or BinaryKind.RotateRight => Write.Text("rotl64("),
            _ => Write.Text("shr64("),
        }
        + Of(line, 0) + (kind == BinaryKind.RotateRight ? Write.Text(", 0u - ") : Write.Text(", ")) + Word(line, 1) + Write.Text(")");

    static bool IsArithmetic(BinaryKind kind) => kind is BinaryKind.Add or BinaryKind.Subtract or BinaryKind.Multiply or BinaryKind.Divide;

    /// <summary>Single precision goes through double. Its 53 bits are enough that rounding twice is rounding once.</summary>
    static Write Floating(Ref<Instruction> line, BinaryKind kind, bool isSingle) =>
        (isSingle && IsArithmetic(kind) ? Write.Text("f32_from_f64(") : Write.Nothing)
        + kind switch
        {
            BinaryKind.Equal => Write.Text("eq_f64("),
            BinaryKind.NotEqual => Write.Text("!eq_f64("),
            BinaryKind.Less or BinaryKind.Greater => Write.Text("lt_f64("),
            BinaryKind.LessOrEqual or BinaryKind.GreaterOrEqual => Write.Text("le_f64("),
            BinaryKind.Add => Write.Text("add_f64("),
            BinaryKind.Subtract => Write.Text("sub_f64("),
            BinaryKind.Multiply => Write.Text("mul_f64("),
            _ => Write.Text("div_f64("),
        }
        + Double(line, kind is BinaryKind.Greater or BinaryKind.GreaterOrEqual ? 1 : 0, isSingle) + Write.Text(", ") + Double(line, kind is BinaryKind.Greater or BinaryKind.GreaterOrEqual ? 0 : 1, isSingle)
        + (isSingle && IsArithmetic(kind) ? Write.Text("))") : Write.Text(")"));

    static Write Double(Ref<Instruction> line, int operand, bool isSingle) => isSingle ? Write.Text("f64_from_f32(") + Of(line, operand) + Write.Text(")") : Of(line, operand);

    static Write Convert(Ref<Instruction> line) => KindOf(line, 0) switch
    {
        Primitive.F32 => Write.Text("f64_from_f32(") + Of(line, 0) + Write.Text(")"),
        Primitive.F64 => line.Kind switch
        {
            Primitive.F32 => Write.Text("f32_from_f64(") + Of(line, 0) + Write.Text(")"),
            Primitive.I64 => Write.Text("i64_from_f64(") + Of(line, 0) + Write.Text(")"),
            Primitive.U64 => Write.Text("u64_from_f64(") + Of(line, 0) + Write.Text(")"),
            Primitive.U32 => Write.Text("u32_from_f64(") + Of(line, 0) + Write.Text(")"),
            _ => BeforeFitted(line.Kind) + Write.Text("bitcast<u32>(i32_from_f64(") + Of(line, 0) + Write.Text("))") + AfterFitted(line.Kind),
        },
        _ => line.Kind switch
        {
            Primitive.F32 => (IsSigned(KindOf(line, 0)) ? Write.Text("f32_from_i64(") : Write.Text("f32_from_u64(")) + Wide(line, 0) + Write.Text(")"),
            Primitive.F64 => (IsSigned(KindOf(line, 0)) ? Write.Text("f64_from_i64(") : Write.Text("f64_from_u64(")) + Wide(line, 0) + Write.Text(")"),
            Primitive.I64 or Primitive.U64 => Wide(line, 0),
            Primitive.Bool when IsWide(KindOf(line, 0)) => Write.Text("any(") + Of(line, 0) + Write.Text(" != vec2<u32>(0u, 0u))"),
            _ => BeforeFitted(line.Kind) + Word(line, 0) + AfterFitted(line.Kind),
        },
    };

    /// <summary>A word of a value. Words that are compared without a sign have the order of the values.</summary>
    static Write OrderedWord(Ref<Instruction> line) => KindOf(line, 0) switch
    {
        Primitive.U64 => Of(line, 0) + (line.A == 1 ? Write.Text(".y") : Write.Text(".x")),
        Primitive.I64 or Primitive.F64 => Of(line, 0) + (line.A == 1 ? Write.Text(".y ^ 0x80000000u") : Write.Text(".x")),
        Primitive.F32 => Of(line, 0) + Write.Text(" ^ 0x80000000u"),
        Primitive.I8 or Primitive.I16 or Primitive.I32 => Word(line, 0) + Write.Text(" ^ 0x80000000u"),
        _ => Word(line, 0),
    };

    // What has any number of operands, and what fills the holes of frames.

    static Write Piece(Ref<Instruction> line, bool isShared) => line.Do switch
    {
        Act.Put => Of(line, 0),
        Act.PutWord => Word(line, 0),
        Act.PutNumber => Number(line.A),
        Act.PutType => Type(line.Kind),
        Act.PutPlace => PlaceOf(line.A),
        Act.PutSize => SizeOf(line.A),
        Act.PutRows => RowsOf(line.A),
        Act.Has => Begin(line) + Write.Text("has") + Number(line.A) + Write.Text("("),
        Act.Call => Begin(line) + Write.Text("F") + Number(line.A) + Write.Text("("),
        Act.ReturnAll => Texts.Indent(line.Depth) + Write.Text("return R") + Number(line.A) + Write.Text("("),
        Act.FirstOperand => Of(line, 0),
        Act.NextOperand => Write.Text(", ") + Of(line, 0),
        Act.FirstWord => Word(line, 0),
        Act.NextWord => Write.Text(", ") + Word(line, 0),
        Act.EndOfCall => Write.Text(");\n"),
        Act.Bucket => Begin(line) + Write.Text("bitcast<i32>("),
        Act.HashedKey => Begin(line),
        Act.EndOfLine => Write.Text(";\n"),
        Act.Hash => Write.Text("hash_word("),
        Act.NoHash => Write.Text("0u"),
        Act.Hashed => Write.Text(", ") + Word(line, 0) + Write.Text(")"),
        Act.EndOfBucket => Write.Text(" % max(bitcast<u32>(") + Of(line, 0) + Write.Text("), 1u));\n"),
        Act.OverChain => Texts.Indent(line.Depth) + Write.Text("for (var ") + Write.Bytes(line.Result) + Write.Text(" = bitcast<i32>(") + Read(isShared) + Column(line.A) + Write.Text(" + "),
        Act.EndOfChain => Write.Text(" % n") + Number(line.A) + EndOfRead(isShared) + Write.Text("); ") + Write.Bytes(line.Result) + Write.Text(" >= 0; ") + Write.Bytes(line.Result) + Write.Text(" = bitcast<i32>(")
            + Read(isShared) + Column(line.B) + Write.Text(" + bitcast<u32>(") + Write.Bytes(line.Result) + Write.Text(")") + EndOfRead(isShared) + Write.Text("))\n"),
        Act.OverSet => Texts.Indent(line.Depth) + Write.Text("for (var ") + Write.Bytes(line.Result) + Write.Text(" = ") + Of(line, 0) + Write.Text("; ") + Write.Bytes(line.Result) + Write.Text(" >= 0; ") + Write.Bytes(line.Result)
            + Write.Text(" = next_of_set(") + Place(line) + Write.Text(", ") + Write.Bytes(line.Result) + Write.Text(", ") + Of(line, 1) + Write.Text(", ") + Of(line, 2) + Write.Text("))\n"),
        _ => Write.Nothing,
    };

    static Write Begin(Ref<Instruction> line) => Texts.Indent(line.Depth) + Write.Text("let ") + Write.Bytes(line.Result) + Write.Text(" = ");

    // What rows store.

    static Write Store(Ref<Instruction> line, bool isShared) =>
        line.B == 0
            ? Texts.Indent(line.Depth) + StoreAt(isShared) + Row(line, 0) + StoreValue(isShared) + Word(line, 1) + EndOfStore(isShared) + Write.Text("\n")
            : Texts.Indent(line.Depth) + StoreAt(isShared) + Column(line.A) + Write.Text(" + 2u * bitcast<u32>(") + Of(line, 0) + Write.Text(")") + StoreValue(isShared) + Wide(line, 1) + Write.Text(".x") + EndOfStore(isShared) + Write.Text("\n")
                + Texts.Indent(line.Depth) + StoreAt(isShared) + Column(line.A) + Write.Text(" + 2u * bitcast<u32>(") + Of(line, 0) + Write.Text(") + 1u") + StoreValue(isShared) + Wide(line, 1) + Write.Text(".y") + EndOfStore(isShared) + Write.Text("\n");

    static Write Other(Ref<Instruction> line, bool isShared) => line.Do switch
    {
        Act.Declare => Write.Text("var ") + Write.Bytes(line.Result) + Write.Text(": ") + Type(line.Kind) + Write.Text(";"),
        Act.Vary => Write.Text("var ") + Write.Bytes(line.Result) + Write.Text(" = ") + Of(line, 0) + Write.Text(";"),
        Act.NewArray => Write.Text("var ") + Write.Bytes(line.Result) + Write.Text(": array<i32, ") + Number(line.A) + Write.Text(">;"),
        Act.NamePlace => Write.Text("let ") + Column(line.A) + Write.Text(" = ") + PlaceOf(line.A) + Write.Text(";"),
        Act.NameSize => Write.Text("let n") + Number(line.A) + Write.Text(" = ") + SizeOf(line.A) + Write.Text(";"),
        Act.Await => Write.Text("var ") + Write.Bytes(line.Result) + Write.Text(" = -1i; for (var i_ = 0u; i_ < 65536u && ") + Of(line, 0) + Write.Text(" >= 0i && ") + Write.Bytes(line.Result) + Write.Text(" < 0i; i_++) { ")
            + Write.Bytes(line.Result) + Write.Text(" = bitcast<i32>(") + Read(isShared) + Row(line, 0) + EndOfRead(isShared) + Write.Text("); }"),
        Act.Mark => StoreAt(isShared) + Row(line, 0) + StoreValue(isShared) + Write.Text("1u") + EndOfStore(isShared),
        Act.Lower => Write.Text("atomicMin(&heap[") + Row(line, 0) + Write.Text("], ") + Word(line, 1) + Write.Text(");"),
        Act.Raise => Write.Text("atomicMax(&heap[") + Row(line, 0) + Write.Text("], ") + Word(line, 1) + Write.Text(");"),

        // Whoever makes the low word wrap also adds what that carries, and the order does not matter.
        Act.AddTo => Write.Text("{ let place_ = ") + Column(line.A) + Write.Text(" + 2u * bitcast<u32>(") + Of(line, 0) + Write.Text("); let low_ = atomicAdd(&heap[place_], ") + Wide(line, 1)
            + Write.Text(".x); atomicAdd(&heap[place_ + 1u], ") + Wide(line, 1) + Write.Text(".y + select(0u, 1u, low_ + ") + Wide(line, 1) + Write.Text(".x < ") + Wide(line, 1) + Write.Text(".x)); }"),
        Act.CountMade => Write.Text("made += 1u;"),

        // The words of a value go into the record of a new fact, and what else a part of a rule leaves into variables of the thread.
        Act.KeepMade => Write.Text("record[") + Number(line.A) + Write.Text("] = ") + (line.B == 0 ? Word(line, 0) + Write.Text(";")
            : Of(line, 0) + Write.Text(".x; record[") + Number(line.A + 1) + Write.Text("] = ") + Of(line, 0) + Write.Text(".y;")),
        Act.Go => Write.Text("next_first = ") + Word(line, 0) + Write.Text("; next_count = select(0u, ") + Word(line, 1) + Write.Text(", ") + Of(line, 1) + Write.Text(" > 0);"),
        Act.Follow => Write.Text("next_first = ") + Word(line, 0) + Write.Text(";"),
        Act.CountFor => Write.Text("record[0] = ") + Number(line.A + 1) + Write.Text("u << ") + Number(Canopy.WebGpu.GpuAdvancing.RuleAt) + Write.Text("u;"),
        Act.Insert => Write.Text("record[0] |= ") + Number(line.A + 1) + Write.Text("u;"),
        Act.TooDeep => Write.Text("if (bitcast<i32>(record[") + Number(line.A) + Write.Text("]) > ") + Number(line.B) + Write.Text(") { record[0] |= 0x80000000u; }"),
        Act.Reach => Write.Text("if (") + Of(line, 0) + Write.Text(") { mark") + Number(line.A) + Write.Text("(bitcast<u32>(") + Of(line, 1) + Write.Text(")); }"),
        Act.SpreadLower => Write.Text("if (") + Of(line, 0) + Write.Text(") { mark") + Number(line.A) + Write.Text("(bitcast<u32>(") + Of(line, 1) + Write.Text("), ") + Word(line, 2) + Write.Text("); }"),
        Act.CountRow => Write.Text("if (") + Of(line, 0) + Write.Text(") { atomicAdd(&numbers[") + Number(line.B) + Write.Text("], 1u); }"),
        Act.Return => Write.Text("return ") + Of(line, 0) + Write.Text(";"),
        _ => Write.Text("return;"),
    };

    // Folds. The state's field is called s, and those of totals a and their number. A map with few states has a field for each of them.

    static Write FieldName(int total) => total < 0 ? Write.Text("s") : Write.Text("a") + Number(total);

    static Write Fold(Ref<Instruction> line) => line.Do switch
    {
        Act.MapFieldOf => Of(line, 0) + Write.Text(".") + FieldName(line.A) + (line.B < 0 ? Write.Text("[i]") : Write.Text("_") + Number(line.B)),
        Act.DeclareField => FieldName(line.A) + Write.Text("_") + Number(line.B) + Write.Text(": ") + Type(line.Kind) + Write.Text(", "),
        Act.DeclareArray => FieldName(line.A) + Write.Text(": array<") + Type(line.Kind) + Write.Text(", ") + Number(line.B) + Write.Text(">, "),
        Act.DeclareTotal => FieldName(line.A) + Write.Text(": ") + Type(line.Kind) + Write.Text(", "),
        Act.PickOpen => Write.Text("select("),
        Act.PickNext => Write.Text(", ") + Of(line, 0) + Write.Text(".") + FieldName(line.A) + Write.Text("_") + Number(line.B) + Write.Text(", ") + Of(line, 1) + Write.Text(" == ") + Number(line.B) + Write.Text("u)"),
        Act.PickPlace => Of(line, 0) + Write.Text(".") + FieldName(line.A) + Write.Text("[") + Of(line, 1) + Write.Text("]"),
        Act.SumOpen => IsWide(line.Kind) ? Write.Text("add64(") : Write.Nothing,
        Act.SumBetween => IsWide(line.Kind) ? Write.Text(", ") : Write.Text(" + "),
        Act.SumClose => IsWide(line.Kind) ? Write.Text(")") : Write.Nothing,
        Act.LoadTotal => IsWide(line.Kind)
            ? Write.Text("vec2<u32>(heap[") + Of(line, 0) + Write.Text(" + ") + Number(line.B) + Write.Text("u], heap[") + Of(line, 0) + Write.Text(" + ") + Number(line.B + 1) + Write.Text("u])")
            : Write.Text("heap[") + Of(line, 0) + Write.Text(" + ") + Number(line.B) + Write.Text("u]"),
        _ => IsWide(line.Kind)
            ? Write.Text("heap[") + Of(line, 0) + Write.Text(" + ") + Number(line.B) + Write.Text("u] = ") + Of(line, 1) + Write.Text(".x; heap[") + Of(line, 0) + Write.Text(" + ") + Number(line.B + 1) + Write.Text("u] = ")
                + Of(line, 1) + Write.Text(".y; ")
            : Write.Text("heap[") + Of(line, 0) + Write.Text(" + ") + Number(line.B) + Write.Text("u] = ") + Of(line, 1) + Write.Text("; "),
    };
}

/// <summary>Writes the kernels of the WebGPU back end.</summary>
[Pipeline(
    Inputs = [typeof(CardKernel), typeof(Instruction), typeof(Operand), typeof(LibraryText), typeof(LibraryNeed), typeof(byte)], Stages = [typeof(WgslUses), typeof(WgslCode)], Outputs = [typeof(KernelSize)])]
public static partial class WgslWriting;
