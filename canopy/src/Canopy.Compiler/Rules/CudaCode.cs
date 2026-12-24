using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The kernels of the CUDA back end, in the C that CudaText reads. Numbers with 64 bits and double are the card's own.

[Stage(Reads = [typeof(CardKernel), typeof(Instruction), typeof(Operand), typeof(byte)])]
public static class CudaCode
{
    [Rule]
    static Facts<KernelSize> Sizes(Table<CardKernel> kernels) => from kernel in kernels.Rows from line in kernel.Lines.Rows select new KernelSize(kernel, Code(line).Size);

    [Rule]
    static Bytes Kernels(Table<CardKernel> kernels) => (from kernel in kernels.Rows from line in kernel.Lines.Rows orderby kernel, line select line).WriteBytes(line => Code(line));

    static bool IsStatement(Act act) => act is >= Act.Forever and <= Act.Continue;

    static bool IsValue(Act act) => act is Act.Copy or Act.Vary or >= Act.Load and <= Act.LoadArray and not Act.Await;

    static bool IsPiece(Act act) => act is >= Act.Has and <= Act.OverSet or >= Act.Put and <= Act.EndOfLine or Act.ReturnField;

    static Write Code(Ref<Instruction> line) =>
        IsPiece(line.Do) ? Piece(line)
        : IsStatement(line.Do) ? Texts.Indent(line.Depth) + Statement(line) + Write.Text("\n")
        : IsValue(line.Do) ? Texts.Indent(line.Depth) + Type(line.Kind) + Write.Text(" ") + Write.Bytes(line.Result) + Write.Text(" = ") + Value(line) + Write.Text(";\n")
        : Texts.Indent(line.Depth) + Other(line) + Write.Text("\n");

    static Write Of(Ref<Instruction> line, int number) => line.Operands.At(number) is { } operand ? Write.Bytes(operand.Text) : Write.Nothing;

    static Write Number(int number) => number < 0 ? Write.Text("-") + Texts.Decimal(-number) : Texts.Decimal(number);

    static Write Column(Ref<Instruction> line) => Write.Text("c") + Number(line.A);

    static Write Row(Ref<Instruction> line, int operand) => Column(line) + Write.Text("[") + Of(line, operand) + Write.Text("]");

    static Write Type(Primitive kind) => kind switch
    {
        Primitive.Bool => Write.Text("bool"),
        Primitive.I8 or Primitive.I16 or Primitive.I32 => Write.Text("int"),
        Primitive.I64 => Write.Text("long"),
        Primitive.U64 => Write.Text("ulong"),
        Primitive.F32 => Write.Text("float"),
        Primitive.F64 => Write.Text("double"),
        _ => Write.Text("uint"),
    };

    static Primitive KindOf(Ref<Instruction> line, int number) => line.Operands.At(number) is { } operand ? operand.Kind : Primitive.Bool;

    static bool IsWide(Primitive kind) => kind is Primitive.I64 or Primitive.U64 or Primitive.F64;

    /// <summary>The low 32 bits of a value.</summary>
    static Write Word(Ref<Instruction> line, int number) => KindOf(line, number) switch
    {
        Primitive.F32 => Write.Text("as_uint(") + Of(line, number) + Write.Text(")"),
        Primitive.F64 => Write.Text("(uint)as_ulong(") + Of(line, number) + Write.Text(")"),
        Primitive.U8 or Primitive.U16 or Primitive.U32 => Of(line, number),
        _ => Write.Text("(uint)") + Of(line, number),
    };

    static Write Wide(Ref<Instruction> line, int number) => KindOf(line, number) switch
    {
        Primitive.F64 => Write.Text("as_ulong(") + Of(line, number) + Write.Text(")"),
        Primitive.F32 => Write.Text("(ulong)as_uint(") + Of(line, number) + Write.Text(")"),
        Primitive.U64 => Of(line, number),
        Primitive.I8 or Primitive.I16 or Primitive.I32 or Primitive.I64 => Write.Text("(ulong)(long)") + Of(line, number),
        _ => Write.Text("(ulong)") + Of(line, number),
    };

    // The low bits of a number as a small one come between these.

    static Write BeforeFitted(Primitive kind) => kind switch
    {
        Primitive.Bool => Write.Text("("),
        Primitive.I8 => Write.Text("(sbyte)("),
        Primitive.U8 => Write.Text("(byte)("),
        Primitive.I16 => Write.Text("(short)("),
        Primitive.U16 => Write.Text("(ushort)("),
        _ => Write.Text("(") + Type(kind) + Write.Text(")("),
    };

    static Write AfterFitted(Primitive kind) => kind == Primitive.Bool ? Write.Text(" != 0u)") : Write.Text(")");

    static Write Statement(Ref<Instruction> line) => line.Do == Act.OverCount
        ? Write.Text("for (int ") + Of(line, 0) + Write.Text(" = 0; ") + Of(line, 0) + Write.Text(" < ") + Of(line, 1) + Write.Text("; ") + Of(line, 0) + Write.Text("++) {")
        : CpuCode.Statement(line);

    static Write Value(Ref<Instruction> line) => line.Do switch
    {
        Act.Load => Load(line),
        Act.RowCount => Write.Text("(int)state[") + Number(16 + line.A) + Write.Text("u]"),
        Act.Choose => Write.Text("(") + Of(line, 0) + Write.Text(" ? ") + Of(line, 1) + Write.Text(" : ") + Of(line, 2) + Write.Text(")"),
        Act.Unary => Unary(line, (UnaryKind)line.A),
        Act.Binary => Binary(line, (BinaryKind)line.A, KindOf(line, 0)),
        Act.Convert => Convert(line, KindOf(line, 0)),
        Act.Word => OrderedWord(line, KindOf(line, 0)),
        Act.HasBit => Write.Text("((uint)") + Of(line, 0) + Write.Text(" / 32u < n") + Number(line.A) + Write.Text(" ? ((") + Column(line) + Write.Text("[(uint)") + Of(line, 0) + Write.Text(" >> 5] >> ((uint)") + Of(line, 0)
            + Write.Text(" & 31u)) & 1u) != 0u : false)"),
        Act.TakeOne => Write.Text("(int)atomicAdd(&") + Row(line, 0) + Write.Text(", none)"),
        Act.IsSampled => Write.Text("is_sampled(") + Of(line, 0) + Write.Text(")"),
        Act.LoadArray => Of(line, 0) + Write.Text("[") + Of(line, 1) + Write.Text("]"),
        _ => Of(line, 0),
    };

    /// <summary>A row of a column. If the row may not exist, that is asked first.</summary>
    static Write Load(Ref<Instruction> line) =>
        line.From == Primitive.I64 && !IsWide(line.Kind) ? BeforeFitted(line.Kind) + Write.Text("(uint)") + Entry(line) + AfterFitted(line.Kind)
        : line.Kind switch
        {
            Primitive.Bool => Write.Text("(") + Entry(line) + Write.Text(" != 0u)"),
            Primitive.F32 => Write.Text("as_float(") + Entry(line) + Write.Text(")"),
            Primitive.F64 => Write.Text("as_double(") + Entry(line) + Write.Text(")"),
            _ => Write.Text("(") + Type(line.Kind) + Write.Text(")") + Entry(line),
        };

    static Write Entry(Ref<Instruction> line) =>
        line.B == 0 ? Row(line, 0)
        : Write.Text("((uint)") + Of(line, 0) + Write.Text(" < n") + Number(line.A) + Write.Text(" ? ") + Row(line, 0) + (line.From == Primitive.I64 ? Write.Text(" : 0ul)") : Write.Text(" : 0u)"));

    static Write Unary(Ref<Instruction> line, UnaryKind kind) => kind switch
    {
        UnaryKind.Not => Write.Text("!") + Of(line, 0),
        UnaryKind.Negate => line.Kind is Primitive.F32 or Primitive.F64 ? Write.Text("-") + Of(line, 0) : BeforeFitted(line.Kind) + Write.Text("-") + Of(line, 0) + AfterFitted(line.Kind),
        UnaryKind.Complement => BeforeFitted(line.Kind) + Write.Text("~") + Of(line, 0) + AfterFitted(line.Kind),
        _ => (kind == UnaryKind.PopCount ? Write.Text("popc(") : kind == UnaryKind.LeadingZeros ? Write.Text("clz(") : Write.Text("ctz(")) + (IsWide(KindOf(line, 0)) ? Of(line, 0) : Word(line, 0)) + Write.Text(")"),
    };

    static Write Suffix(Primitive kind) => kind switch
    {
        Primitive.I64 => Write.Text("i64("),
        Primitive.U64 => Write.Text("u64("),
        Primitive.F32 => Write.Text("f32("),
        Primitive.F64 => Write.Text("f64("),
        Primitive.I32 => Write.Text("i32("),
        _ => Write.Text("u32("),
    };

    static Write Both(Ref<Instruction> line) => Of(line, 0) + Write.Text(", ") + Of(line, 1) + Write.Text(")");

    static Write Binary(Ref<Instruction> line, BinaryKind kind, Primitive type) =>
        kind is >= BinaryKind.Equal and <= BinaryKind.GreaterOrEqual ? Write.Text("(") + Of(line, 0) + CpuCode.Between(kind, line.Kind) + Of(line, 1) + Write.Text(")")
        : type == Primitive.Bool ? Write.Text("(") + Of(line, 0) + (kind == BinaryKind.And ? Write.Text(" && ") : kind == BinaryKind.Or ? Write.Text(" || ") : Write.Text(" != ")) + Of(line, 1) + Write.Text(")")
        : type is Primitive.F32 or Primitive.F64
            ? (kind == BinaryKind.Add ? Write.Text("add_") : kind == BinaryKind.Subtract ? Write.Text("sub_") : kind == BinaryKind.Multiply ? Write.Text("mul_") : Write.Text("div_")) + Suffix(type) + Both(line)
        : BeforeFitted(line.Kind) + Whole(line, kind, type) + AfterFitted(line.Kind);

    static Write Whole(Ref<Instruction> line, BinaryKind kind, Primitive type) => kind switch
    {
        BinaryKind.Min => Write.Text("min(") + Both(line),
        BinaryKind.Max => Write.Text("max(") + Both(line),
        BinaryKind.AddSaturating or BinaryKind.SubtractSaturating => type is Primitive.I32 or Primitive.U32 or Primitive.I64 or Primitive.U64
            ? (kind == BinaryKind.AddSaturating ? Write.Text("add_sat_") : Write.Text("sub_sat_")) + Suffix(type) + Both(line)
            : Write.Text("min(max((int)") + Of(line, 0) + (kind == BinaryKind.AddSaturating ? Write.Text(" + (int)") : Write.Text(" - (int)")) + Of(line, 1) + type switch
            {
                Primitive.I8 => Write.Text(", -128), 127)"),
                Primitive.U8 => Write.Text(", 0), 255)"),
                Primitive.I16 => Write.Text(", -32768), 32767)"),
                _ => Write.Text(", 0), 65535)"),
            },
        BinaryKind.ShiftLeft => Of(line, 0) + Write.Text(" << ") + By(line, type),
        BinaryKind.ShiftRight => Of(line, 0) + Write.Text(" >> ") + By(line, type),
        BinaryKind.ShiftRightUnsigned => Bits(line, type) + Write.Text(" >> ") + By(line, type),
        BinaryKind.RotateLeft => Rotated(type) + Bits(line, type) + Write.Text(", ") + Word(line, 1) + Write.Text(")"),
        BinaryKind.RotateRight => Rotated(type) + Bits(line, type) + Write.Text(", 0u - ") + Word(line, 1) + Write.Text(")"),
        _ => Of(line, 0) + CpuCode.Between(kind, line.Kind) + Of(line, 1),
    };

    static Write Rotated(Primitive type) => IsWide(type) ? Write.Text("rotl64(") : Write.Text("rotl32(");

    static Write Bits(Ref<Instruction> line, Primitive type) => (IsWide(type) ? Write.Text("(ulong)") : Write.Text("(uint)")) + Of(line, 0);

    /// <summary>A shift uses the low bits of its count, as .NET does.</summary>
    static Write By(Ref<Instruction> line, Primitive type) => Write.Text("(") + Word(line, 1) + (IsWide(type) ? Write.Text(" & 63u)") : Write.Text(" & 31u)"));

    static Write Convert(Ref<Instruction> line, Primitive from) => from switch
    {
        Primitive.F32 => Write.Text("f64_from_f32(") + Of(line, 0) + Write.Text(")"),
        Primitive.F64 => line.Kind switch
        {
            Primitive.F32 => Write.Text("f32_from_f64(") + Of(line, 0) + Write.Text(")"),
            Primitive.I64 => Write.Text("i64_from_f64(") + Of(line, 0) + Write.Text(")"),
            Primitive.U64 => Write.Text("u64_from_f64(") + Of(line, 0) + Write.Text(")"),
            Primitive.U32 => Write.Text("u32_from_f64(") + Of(line, 0) + Write.Text(")"),
            _ => BeforeFitted(line.Kind) + Write.Text("i32_from_f64(") + Of(line, 0) + Write.Text(")") + AfterFitted(line.Kind),
        },
        _ => line.Kind is Primitive.F32 or Primitive.F64 ? Write.Text("(") + Type(line.Kind) + Write.Text(")") + Of(line, 0) : BeforeFitted(line.Kind) + Of(line, 0) + AfterFitted(line.Kind),
    };

    /// <summary>A word of a value. Words that are compared without a sign have the order of the values.</summary>
    static Write OrderedWord(Ref<Instruction> line, Primitive kind) => kind switch
    {
        Primitive.U64 or Primitive.I64 or Primitive.F64 =>
            (line.A == 1 ? Write.Text("(uint)(") : Write.Text("(uint)")) + (kind == Primitive.F64 ? Write.Text("as_ulong(") + Of(line, 0) + Write.Text(")") : Write.Text("(ulong)") + Of(line, 0))
            + (line.A != 1 ? Write.Nothing : kind == Primitive.U64 ? Write.Text(" >> 32)") : Write.Text(" >> 32) ^ 0x80000000u")),
        Primitive.F32 or Primitive.I8 or Primitive.I16 or Primitive.I32 => Word(line, 0) + Write.Text(" ^ 0x80000000u"),
        _ => Word(line, 0),
    };

    static Write Begin(Ref<Instruction> line) => Texts.Indent(line.Depth) + Type(line.Kind) + Write.Text(" ") + Write.Bytes(line.Result) + Write.Text(" = ");

    static Write Piece(Ref<Instruction> line) => line.Do switch
    {
        Act.Put => Of(line, 0),
        Act.PutType => Type(line.Kind),
        Act.PutNumber => Number(line.A),
        Act.Has => Begin(line) + Write.Text("has") + Number(line.A) + Write.Text("("),
        Act.Call => Texts.Indent(line.Depth) + (line.B == 1 ? Write.Text("R") + Number(line.A) : Type(line.Kind)) + Write.Text(" ") + Write.Bytes(line.Result) + Write.Text(" = F") + Number(line.A) + Write.Text("("),
        Act.ReturnAll => Texts.Indent(line.Depth) + Write.Text("{ R") + Number(line.A) + Write.Text(" result_; "),
        Act.ReturnField => Write.Text("result_.v") + Number(line.A) + Write.Text(" = ") + Of(line, 0) + Write.Text("; "),
        Act.EndOfLine => line.A == 1 ? Write.Text("return result_; }\n") : Write.Text(";\n"),
        Act.FirstOperand => Of(line, 0),
        Act.NextOperand => Write.Text(", ") + Of(line, 0),
        Act.FirstWord => Word(line, 0),
        Act.NextWord => Write.Text(", ") + Word(line, 0),
        Act.EndOfCall => Write.Text(");\n"),
        Act.Bucket => Begin(line) + Write.Text("(int)("),
        Act.HashedKey => Begin(line),
        Act.Hash => Write.Text("hash_word("),
        Act.NoHash => Write.Text("0u"),
        Act.Hashed => Write.Text(", ") + Word(line, 0) + Write.Text(")"),
        Act.EndOfBucket => Write.Text(" % max((uint)") + Of(line, 0) + Write.Text(", 1u));\n"),
        Act.OverChain => Texts.Indent(line.Depth) + Write.Text("for (var ") + Write.Bytes(line.Result) + Write.Text(" = (int)") + Column(line) + Write.Text("["),
        Act.EndOfChain => Write.Text(" % n") + Number(line.A) + Write.Text("]; ") + Write.Bytes(line.Result) + Write.Text(" >= 0; ") + Write.Bytes(line.Result) + Write.Text(" = (int)c") + Number(line.B) + Write.Text("[")
            + Write.Bytes(line.Result) + Write.Text("])\n"),
        _ => Texts.Indent(line.Depth) + Write.Text("for (var ") + Write.Bytes(line.Result) + Write.Text(" = ") + Of(line, 0) + Write.Text("; ") + Write.Bytes(line.Result) + Write.Text(" >= 0; ") + Write.Bytes(line.Result)
            + Write.Text(" = (") + Of(line, 1) + Write.Text(" ? (") + Write.Bytes(line.Result) + Write.Text(" + 1 < ") + Of(line, 2) + Write.Text(" ? ") + Write.Bytes(line.Result) + Write.Text(" + 1 : -1) : (int)")
            + Column(line) + Write.Text("[") + Write.Bytes(line.Result) + Write.Text("]))\n"),
    };

    static Write Other(Ref<Instruction> line) => line.Do switch
    {
        Act.Declare => Type(line.Kind) + Write.Text(" ") + Write.Bytes(line.Result) + Write.Text(";"),
        Act.NewArray => Write.Text("int ") + Write.Bytes(line.Result) + Write.Text("[") + Number(line.A) + Write.Text("];"),
        Act.Leb => Write.Text("var ") + Write.Bytes(line.Result) + Write.Text(" = leb_of(") + Wide(line, 0) + (line.A == 1 ? Write.Text(", true);") : Write.Text(", false);")),
        Act.Store => Row(line, 0) + Write.Text(" = ") + (line.B == 1 ? Wide(line, 1) : Word(line, 1)) + Write.Text(";"),
        Act.KeepMade => Write.Text("x") + Number(line.A) + Write.Text(" = ") + (line.B == 1 ? Wide(line, 0) : Word(line, 0)) + Write.Text(";"),
        Act.Go => Write.Text("next_first = (uint)") + Of(line, 0) + Write.Text("; next_count = ") + Of(line, 1) + Write.Text(" > 0 ? (uint)") + Of(line, 1) + Write.Text(" : 0u;"),
        Act.Follow => Write.Text("next_first = (uint)") + Of(line, 0) + Write.Text("; next_count = ") + Of(line, 0) + Write.Text(" >= 0 ? 1u : 0u;"),
        Act.CountFor => Write.Text("made_by = ") + Number(line.A) + Write.Text("u;"),
        Act.Insert => Write.Text("target = ") + Number(line.A) + Write.Text("u;"),
        Act.Mark => Row(line, 0) + Write.Text(" = 1u;"),
        Act.Lower => Write.Text("atomicMin(&") + Row(line, 0) + Write.Text(", ") + Word(line, 1) + Write.Text(");"),
        Act.Raise => Write.Text("atomicMax(&") + Row(line, 0) + Write.Text(", ") + Word(line, 1) + Write.Text(");"),
        Act.AddTo => Write.Text("atomicAdd(&") + Row(line, 0) + Write.Text(", ") + Wide(line, 1) + Write.Text(");"),
        Act.CountMade => Write.Text("made += 1u;"),
        Act.Reach => Write.Text("if (") + Of(line, 0) + Write.Text(") { mark") + Number(line.A) + Write.Text("((uint)") + Of(line, 1) + Write.Text("); }"),
        Act.SpreadLower => Write.Text("if (") + Of(line, 0) + Write.Text(") { mark") + Number(line.A) + Write.Text("((uint)") + Of(line, 1) + Write.Text(", ") + Word(line, 2) + Write.Text("); }"),
        Act.CountRow => Write.Text("if (") + Of(line, 0) + Write.Text(") { number") + Number(line.B) + Write.Text(" += 1u; }"),
        Act.Await => Write.Text("int ") + Write.Bytes(line.Result) + Write.Text(" = -1; for (uint i_ = 0u; i_ < 65536u && ") + Of(line, 0) + Write.Text(" >= 0 && ") + Write.Bytes(line.Result) + Write.Text(" < 0; i_++) { ")
            + Write.Bytes(line.Result) + Write.Text(" = (int)read(&") + Row(line, 0) + Write.Text("); }"),
        Act.Return => Write.Text("return ") + Of(line, 0) + Write.Text(";"),
        _ => Write.Text("return;"),
    };
}

/// <summary>Writes the kernels of the CUDA back end.</summary>
[Pipeline(Inputs = [typeof(CardKernel), typeof(Instruction), typeof(Operand), typeof(byte)], Stages = [typeof(CudaCode)], Outputs = [typeof(KernelSize)])]
public static partial class CudaWriting;
