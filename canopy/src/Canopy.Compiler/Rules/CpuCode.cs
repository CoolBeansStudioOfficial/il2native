using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The kernels of the CPU back end, as C#.

[Stage(Reads = [typeof(Instruction), typeof(Operand), typeof(byte)])]
public static class CpuCode
{
    [Rule] static Bytes Kernels(Table<Instruction> lines) => (from line in lines.Rows orderby line select line).WriteBytes(line => Code(line));

    static bool IsStatement(Act act) => act is >= Act.Forever and <= Act.Continue;

    static bool IsValue(Act act) => act is Act.Copy or >= Act.Load and <= Act.LoadArray;

    static bool IsVector(Act act) => act is >= Act.VectorCopy and <= Act.VectorMade;

    static bool IsPiece(Act act) => act is >= Act.Has and <= Act.OverSet;

    static bool IsStored(Act act) => act is >= Act.Store and <= Act.CountMade;

    static Write Code(Ref<Instruction> line) =>
        line.Do == Act.Blank ? Write.Text("\n")
        : IsStatement(line.Do) ? Texts.Indent(line.Depth) + Statement(line) + Write.Text("\n")
        : IsValue(line.Do) ? Let(line) + Value(line) + Write.Text(";\n")
        : IsVector(line.Do) ? Vector(line)
        : IsPiece(line.Do) ? Piece(line)
        : IsStored(line.Do) ? Stored(line)
        : line.Do is >= Act.WriteText and <= Act.StopRow ? Texts.Indent(line.Depth) + Written(line) + Write.Text(";\n")
        : line.Do is >= Act.ClimbInOrder ? Tree(line)
        : line.Do is >= Act.FromFirst ? Frame(line)
        : Head(line);

    /// <summary>What an operand is called.</summary>
    static Write Of(Ref<Instruction> line, int number) => line.Operands.At(number) is { } operand ? Write.Bytes(operand.Text) : Write.Nothing;

    static Write Name(Ref<Instruction> line) => Write.Bytes(line.Result);

    static Write Let(Ref<Instruction> line) => Texts.Indent(line.Depth) + Texts.Keyword(line.Kind) + Write.Text(" ") + Name(line) + Write.Text(" = ");

    internal static Write Statement(Ref<Instruction> line) => line.Do switch
    {
        Act.Forever => Write.Text("while (true) {"),
        Act.BreakUnless => Write.Text("if (!(") + Of(line, 0) + Write.Text(")) { break; }"),
        Act.SkipUnless => Write.Text("if (!(") + Of(line, 0) + (line.A == 1 ? Write.Text(")) { continue; }") : Write.Text(")) { return; }")),
        Act.SetArray => Of(line, 0) + Write.Text("[") + Of(line, 1) + Write.Text("] = ") + Of(line, 2) + Write.Text(";"),
        Act.Set => Of(line, 0) + Write.Text(" = ") + Of(line, 1) + Write.Text(";"),
        Act.If => Write.Text("if (") + Of(line, 0) + Write.Text(")"),
        Act.Else => Write.Text("else"),
        Act.Begin => Write.Text("{"),
        Act.End => Write.Text("}"),
        Act.IfBegin => Write.Text("if (") + Of(line, 0) + Write.Text(") {"),
        Act.ElseBegin => Write.Text("} else {"),
        Act.UnlessBegin => Write.Text("if (!") + Of(line, 0) + Write.Text(") {"),
        Act.OverRows => Write.Text("for (var ") + Of(line, 0) + Write.Text(" = ") + Of(line, 1) + Write.Text("; ") + Of(line, 0) + Write.Text(" < ") + Of(line, 2) + Write.Text("; ") + Of(line, 0) + Write.Text("++)"),
        Act.OverCount => Write.Text("for (var ") + Of(line, 0) + Write.Text(" = 0; ") + Of(line, 0) + Write.Text(" < ") + Of(line, 1) + Write.Text("; ") + Of(line, 0) + Write.Text("++) {"),
        Act.Break => Write.Text("break;"),
        _ => Write.Text("continue;"),
    };

    // Values.

    static Write Value(Ref<Instruction> line) => line.Do switch
    {
        Act.Load => BeforeLoaded(line.Kind, line.From) + (line.B == 0 ? Write.Nothing : Write.Text("global::Canopy.Cpu.CpuColumns.At(")) + (line.B == 2 ? Accessor(line.From) + Write.Text("(") + Number(line.A) + Write.Text(")") : Column(line.A))
            + (line.B == 0 ? Write.Text("[") + Of(line, 0) + Write.Text("]") : Write.Text(", ") + Of(line, 0) + Write.Text(")")) + AfterLoaded(line.Kind),
        Act.RowCount => Write.Text("c.Rows(") + Number(line.A) + Write.Text(")"),
        Act.Choose => Write.Text("(") + Of(line, 0) + Write.Text(" ? ") + Of(line, 1) + Write.Text(" : ") + Of(line, 2) + Write.Text(")"),
        Act.Unary => Unary(line),
        Act.Binary => Binary(line),
        Act.Convert => line.From == Primitive.Bool ? Cast(line.Kind) + Write.Text("(") + Of(line, 0) + Write.Text(" ? 1 : 0)")
            : line.Kind == Primitive.Bool ? Of(line, 0) + Write.Text(" != 0") : Cast(line.Kind) + Of(line, 0),
        Act.Word => Word(line),
        Act.HasBit => Write.Text("global::Canopy.Cpu.CpuColumns.HasBit(") + Column(line.A) + Write.Text(", ") + Of(line, 0) + Write.Text(")"),
        Act.IsSampled => Write.Text("global::Canopy.Cpu.CpuColumns.IsSampled(") + Of(line, 0) + Write.Text(")"),
        Act.Await => Write.Text("global::Canopy.Cpu.CpuColumns.Await(") + Column(line.A) + Write.Text(", ") + Of(line, 0) + Write.Text(")"),
        Act.TakeOne => Write.Text("global::System.Threading.Interlocked.Decrement(ref ") + Column(line.A) + Write.Text("[") + Of(line, 0) + Write.Text("]) + 1"),
        Act.RowOf => Write.Text("x") + Number(line.A) + Write.Text(".Row(") + Column(line.B) + Write.Text(", ") + Of(line, 0) + Write.Text(")"),
        Act.LoadArray => Of(line, 0) + Write.Text("[") + Of(line, 1) + Write.Text("]"),
        _ => Of(line, 0),
    };

    /// <summary>A number that may be below zero.</summary>
    static Write Number(int number) => number < 0 ? Write.Text("-") + Texts.Decimal(-number) : Texts.Decimal(number);

    static Write Column(int column) => Write.Text("c") + Texts.Decimal(column);

    /// <summary>What gives the array of a column that is stored in some way.</summary>
    static Write Accessor(Primitive stored) => Write.Text("c.") + Storage(stored);

    static Write Storage(Primitive stored) => stored switch
    {
        Primitive.I64 => Write.Text("Wide"),
        Primitive.U8 => Write.Text("Bytes"),
        _ => Write.Text("Narrow"),
    };

    static Write Cast(Primitive kind) => Write.Text("(") + Texts.Keyword(kind) + Write.Text(")");

    static Write BeforeLoaded(Primitive kind, Primitive stored) => kind switch
    {
        Primitive.Bool or Primitive.I64 => Write.Nothing,
        Primitive.F32 => Write.Text("global::System.BitConverter.Int32BitsToSingle("),
        Primitive.F64 => Write.Text("global::System.BitConverter.Int64BitsToDouble("),
        Primitive.I32 when stored == Primitive.I32 => Write.Nothing,
        _ => Cast(kind),
    };

    static Write AfterLoaded(Primitive kind) => kind switch
    {
        Primitive.Bool => Write.Text(" != 0"),
        Primitive.F32 or Primitive.F64 => Write.Text(")"),
        _ => Write.Nothing,
    };

    static Write Unary(Ref<Instruction> line) => (UnaryKind)line.A switch
    {
        UnaryKind.Not => Write.Text("!") + Of(line, 0),
        UnaryKind.Negate when line.Kind == Primitive.U64 => Write.Text("0ul - ") + Of(line, 0),
        UnaryKind.Negate => Cast(line.Kind) + Write.Text("(-") + Of(line, 0) + Write.Text(")"),
        UnaryKind.Complement => Cast(line.Kind) + Write.Text("(~") + Of(line, 0) + Write.Text(")"),
        UnaryKind.PopCount => Write.Text("global::System.Numerics.BitOperations.PopCount(") + Unsigned(line) + Write.Text(")"),
        UnaryKind.LeadingZeros => Write.Text("global::System.Numerics.BitOperations.LeadingZeroCount(") + Unsigned(line) + Write.Text(")"),
        _ => Write.Text("global::System.Numerics.BitOperations.TrailingZeroCount(") + Unsigned(line) + Write.Text(")"),
    };

    static Write Unsigned(Ref<Instruction> line) =>
        (line.From is Primitive.I64 or Primitive.U64 or Primitive.F64 ? Write.Text("(ulong)") : Write.Text("(uint)")) + Of(line, 0);

    static bool IsSmall(Primitive kind) => kind is Primitive.I8 or Primitive.U8 or Primitive.I16 or Primitive.U16;

    /// <summary>Whether what C# computes is of the right type already.</summary>
    static bool IsExact(Ref<Instruction> line) => line.From == Primitive.Bool || !(IsSmall(line.Kind) || line.Kind == Primitive.F32);

    static Write Binary(Ref<Instruction> line) =>
        (IsExact(line) ? Write.Nothing : Cast(line.Kind) + Write.Text("("))
        + BeforeFirst((BinaryKind)line.A, line.Kind) + Of(line, 0) + Between((BinaryKind)line.A, line.Kind) + Of(line, 1) + AfterSecond((BinaryKind)line.A, line.Kind)
        + (IsExact(line) ? Write.Nothing : Write.Text(")"));

    static bool IsClamped(BinaryKind kind, Primitive type) => kind is BinaryKind.AddSaturating or BinaryKind.SubtractSaturating && IsSmall(type);

    static Write BeforeFirst(BinaryKind kind, Primitive type) => kind switch
    {
        BinaryKind.RotateLeft => Write.Text("global::System.Numerics.BitOperations.RotateLeft("),
        BinaryKind.RotateRight => Write.Text("global::System.Numerics.BitOperations.RotateRight("),
        BinaryKind.Min => Write.Text("global::System.Math.Min("),
        BinaryKind.Max => Write.Text("global::System.Math.Max("),
        BinaryKind.AddSaturating => IsClamped(kind, type) ? Cast(type) + Write.Text("global::System.Math.Clamp(") : Write.Text("global::Canopy.Arithmetic.AddSaturating("),
        BinaryKind.SubtractSaturating => IsClamped(kind, type) ? Cast(type) + Write.Text("global::System.Math.Clamp(") : Write.Text("global::Canopy.Arithmetic.SubtractSaturating("),
        _ => Write.Nothing,
    };

    internal static Write Between(BinaryKind kind, Primitive type) => kind switch
    {
        BinaryKind.Equal => Write.Text(" == "),
        BinaryKind.NotEqual => Write.Text(" != "),
        BinaryKind.Less => Write.Text(" < "),
        BinaryKind.LessOrEqual => Write.Text(" <= "),
        BinaryKind.Greater => Write.Text(" > "),
        BinaryKind.GreaterOrEqual => Write.Text(" >= "),
        BinaryKind.And => Write.Text(" & "),
        BinaryKind.Or => Write.Text(" | "),
        BinaryKind.Xor => Write.Text(" ^ "),
        BinaryKind.Add => Write.Text(" + "),
        BinaryKind.Subtract => Write.Text(" - "),
        BinaryKind.Multiply => Write.Text(" * "),
        BinaryKind.Divide => Write.Text(" / "),
        BinaryKind.Remainder => Write.Text(" % "),
        BinaryKind.ShiftLeft => Write.Text(" << (int)"),
        BinaryKind.ShiftRight => Write.Text(" >> (int)"),
        BinaryKind.ShiftRightUnsigned => Write.Text(" >>> (int)"),
        BinaryKind.RotateLeft or BinaryKind.RotateRight => Write.Text(", (int)"),
        BinaryKind.AddSaturating when IsClamped(kind, type) => Write.Text(" + "),
        BinaryKind.SubtractSaturating when IsClamped(kind, type) => Write.Text(" - "),
        _ => Write.Text(", "),
    };

    static Write AfterSecond(BinaryKind kind, Primitive type) => kind switch
    {
        BinaryKind.AddSaturating or BinaryKind.SubtractSaturating when IsClamped(kind, type) =>
            Write.Text(", ") + Texts.Keyword(type) + Write.Text(".MinValue, ") + Texts.Keyword(type) + Write.Text(".MaxValue)"),
        BinaryKind.RotateLeft or BinaryKind.RotateRight or BinaryKind.Min or BinaryKind.Max or BinaryKind.AddSaturating or BinaryKind.SubtractSaturating => Write.Text(")"),
        _ => Write.Nothing,
    };

    /// <summary>A word of a value. Words that are compared without a sign have the order of the values.</summary>
    static Write Word(Ref<Instruction> line) => line.From switch
    {
        Primitive.Bool => Of(line, 0) + Write.Text(" ? 1u : 0u"),
        Primitive.U8 or Primitive.U16 or Primitive.U32 => Write.Text("(uint)") + Of(line, 0),
        Primitive.U64 => line.A == 1 ? Write.Text("(uint)(") + Of(line, 0) + Write.Text(" >> 32)") : Write.Text("(uint)") + Of(line, 0),
        Primitive.I64 or Primitive.F64 => Write.Text("(uint)(") + Bits(line) + (line.A == 1 ? Write.Text(" >> 32) ^ 0x80000000u") : Write.Text(")")),
        _ => Write.Text("(uint)(") + Bits(line) + Write.Text(") ^ 0x80000000u"),
    };

    /// <summary>A number, or the bits of one with a point.</summary>
    static Write Bits(Ref<Instruction> line) => line.From switch
    {
        Primitive.F32 => Write.Text("global::System.BitConverter.SingleToInt32Bits(") + Of(line, 0) + Write.Text(")"),
        Primitive.F64 => Write.Text("global::System.BitConverter.DoubleToInt64Bits(") + Of(line, 0) + Write.Text(")"),
        _ => Of(line, 0),
    };

    /// <summary>What has any number of operands.</summary>
    static Write Piece(Ref<Instruction> line) => line.Do switch
    {
        Act.Has => Let(line) + Write.Text("c.Has(") + Number(line.A),
        Act.Call => Texts.Indent(line.Depth) + Write.Text("var ") + Name(line) + Write.Text(" = F") + Number(line.A) + Write.Text("(c"),
        Act.Place => Let(line) + Write.Text("x") + Number(line.A) + Write.Text(".Place("),
        Act.HasKey => Let(line) + Write.Text("x") + Number(line.A) + Write.Text(".Has(") + Column(line.B) + Write.Text(", ") + Of(line, 0),
        Act.WriteCall => Texts.Indent(line.Depth) + Write.Text("F") + Number(line.A) + Write.Text("(c, w") + Number(line.B),
        Act.ReturnAll => Texts.Indent(line.Depth) + Write.Text("return ("),
        Act.FirstOperand => Of(line, 0),
        Act.NextOperand => Write.Text(", ") + Of(line, 0),
        Act.FirstWord => Write.Text("(int)") + Of(line, 0),
        Act.NextWord => Write.Text(", (int)") + Of(line, 0),
        Act.EndOfCall => Write.Text(");\n"),
        Act.Bucket => Let(line) + Write.Text("global::Canopy.Cpu.CpuColumns.Bucket("),
        Act.Hash => Write.Text("global::Canopy.Cpu.CpuColumns.Hash("),
        Act.NoHash => Write.Text("0u"),
        Act.Hashed => Write.Text(", (int)") + Of(line, 0) + Write.Text(")"),
        Act.EndOfBucket => Write.Text(", ") + Of(line, 0) + Write.Text(");\n"),
        Act.OverChain => Texts.Indent(line.Depth) + Write.Text("for (var ") + Name(line) + Write.Text(" = ") + Column(line.A) + Write.Text("[global::Canopy.Cpu.CpuColumns.Slot("),
        Act.EndOfChain => Write.Text(", ") + Column(line.A) + Write.Text(".Length)]; ") + Name(line) + Write.Text(" >= 0; ") + Name(line) + Write.Text(" = ") + Column(line.B) + Write.Text("[") + Name(line) + Write.Text("])\n"),
        _ => Texts.Indent(line.Depth) + Write.Text("for (var ") + Name(line) + Write.Text(" = ") + Of(line, 0) + Write.Text("; ") + Name(line) + Write.Text(" >= 0; ") + Name(line) + Write.Text(" = ")
            + (line.B == 0 ? Write.Nothing : Of(line, 1) + Write.Text(" ? ") + Name(line) + Write.Text(" + 1 < ") + Of(line, 2) + Write.Text(" ? ") + Name(line) + Write.Text(" + 1 : -1 : "))
            + Column(line.A) + Write.Text("[") + Name(line) + Write.Text("])\n"),
    };

    // What rows store.

    /// <summary>A value as the number that stands for it in a column.</summary>
    static Write AsStored(Ref<Instruction> line, int operand, bool isWide) => line.Kind switch
    {
        Primitive.Bool => Of(line, operand) + (isWide ? Write.Text(" ? 1L : 0L") : Write.Text(" ? 1 : 0")),
        Primitive.F32 => Write.Text("global::System.BitConverter.SingleToInt32Bits(") + Of(line, operand) + Write.Text(")"),
        Primitive.F64 => Write.Text("global::System.BitConverter.DoubleToInt64Bits(") + Of(line, operand) + Write.Text(")"),
        _ => (isWide ? Write.Text("(long)") : Write.Text("(int)")) + Of(line, operand),
    };

    /// <summary>The place in a column that the first operand names.</summary>
    static Write Row(Ref<Instruction> line) => Column(line.A) + Write.Text("[") + Of(line, 0) + Write.Text("]");

    static Write Stored(Ref<Instruction> line) => line.Do switch
    {
        Act.Store => Texts.Indent(line.Depth) + Row(line) + Write.Text(" = ") + AsStored(line, 1, line.B == 1) + Write.Text(";\n"),
        Act.SetOne => Texts.Indent(line.Depth) + Row(line) + Write.Text(" = 1;\n"),
        Act.Mark => Texts.Indent(line.Depth) + Write.Text("if (") + Row(line) + Write.Text(" == 0) ") + Row(line) + Write.Text(" = 1;\n"),
        Act.ClaimOne => Texts.Indent(line.Depth) + Write.Text("if (!global::Canopy.Cpu.CpuColumns.Claim(ref ") + Row(line) + Write.Text(", ") + AsStored(line, 1, line.B == 1) + Write.Text(", o.IsShared)) c.Problem = ") + Of(line, 2)
            + Write.Text(";\n"),
        Act.Claim => Texts.Indent(line.Depth) + Write.Text("if (global::Canopy.Cpu.CpuColumns.Begin(ref ") + Row(line) + Write.Text(", o.IsShared)) { "),
        Act.ClaimColumn => Row(line) + Write.Text(" = ") + AsStored(line, 1, line.B == 1) + Write.Text("; "),
        Act.EndOfClaim => Write.Text("global::System.Threading.Volatile.Write(ref ") + Row(line) + Write.Text(", 1); }\n"),
        Act.ElseClaimed => Texts.Indent(line.Depth) + Write.Text("else if ("),
        Act.Differs => Row(line) + Write.Text(" != (") + AsStored(line, 1, line.B == 1) + Write.Text(")"),
        Act.NextDiffers => Write.Text(" || ") + Row(line) + Write.Text(" != (") + AsStored(line, 1, line.B == 1) + Write.Text(")"),
        Act.EndOfDiffers => Write.Text(") c.Problem = ") + Of(line, 0) + Write.Text(";\n"),
        Act.Lower => Texts.Indent(line.Depth) + Write.Text("if (") + Of(line, 1) + Write.Text(" < (uint)") + Row(line) + Write.Text(") global::Canopy.Cpu.CpuColumns.Lower(ref ") + Row(line) + Write.Text(", ") + Of(line, 1)
            + Write.Text(", o.IsShared);\n"),
        Act.Raise => Texts.Indent(line.Depth) + Write.Text("if (") + Of(line, 1) + Write.Text(" > (uint)") + Row(line) + Write.Text(") global::Canopy.Cpu.CpuColumns.Raise(ref ") + Row(line) + Write.Text(", ") + Of(line, 1)
            + Write.Text(", o.IsShared);\n"),
        Act.Reach => Texts.Indent(line.Depth) + Write.Text("if (") + Of(line, 0) + Write.Text(") o.Spread.Reach(") + Spread(line) + Write.Text(");\n"),
        Act.SpreadLower => Texts.Indent(line.Depth) + Write.Text("if (") + Of(line, 0) + Write.Text(") o.Spread.Lower(") + Spread(line) + Write.Text(", c") + Of(line, 2) + Write.Text(", ") + Of(line, 3) + Write.Text(");\n"),
        Act.SpreadRaise => Texts.Indent(line.Depth) + Write.Text("if (") + Of(line, 0) + Write.Text(") o.Spread.Raise(") + Spread(line) + Write.Text(", c") + Of(line, 2) + Write.Text(", ") + Of(line, 3) + Write.Text(");\n"),
        Act.AddTo => Texts.Indent(line.Depth) + Of(line, 0) + Write.Text(".Add(") + Of(line, 1) + Write.Text(", ") + Of(line, 2) + Write.Text(");\n"),
        Act.CountRow => Texts.Indent(line.Depth) + Write.Text("if (") + Of(line, 0) + Write.Text(") number++;\n"),
        Act.Grow => Texts.Indent(line.Depth) + Write.Text("if (made") + ResultNumber(line) + Write.Text(" == ") + ResultName(line) + Write.Text(".Size) { ") + ResultName(line) + Write.Text(".Grow(); ")
            + (line.A < 0 ? Write.Text("made = o.Count; ") : Write.Nothing),
        Act.GrowColumn => ResultColumn(line) + Write.Text(" = ") + ResultName(line) + Write.Text(".") + Storage(line.From) + Write.Text("(") + Number(line.B) + Write.Text("); "),
        Act.EndOfGrow => Write.Text("}\n"),
        Act.StoreMade => Texts.Indent(line.Depth) + ResultColumn(line) + Write.Text("[made") + ResultNumber(line) + Write.Text("] = ") + AsStored(line, 0, line.From == Primitive.I64) + Write.Text(";\n"),
        _ => Texts.Indent(line.Depth) + Write.Text("made") + ResultNumber(line) + (line.Operands.At(0) is null ? Write.Text("++;\n") : Write.Text(" += ") + Of(line, 0) + Write.Text(" ? 1 : 0;\n")),
    };

    static Write Spread(Ref<Instruction> line) => Column(line.A) + Write.Text(", n") + Number(line.A) + Write.Text(", ") + Number(line.B) + Write.Text(", ") + Of(line, 1);

    // One result needs no number.

    static Write ResultNumber(Ref<Instruction> line) => line.A < 0 ? Write.Nothing : Number(line.A);

    static Write ResultName(Ref<Instruction> line) => line.A < 0 ? Write.Text("o") : Write.Text("r") + Number(line.A);

    static Write ResultColumn(Ref<Instruction> line) => line.A < 0 ? Write.Text("o") + Number(line.B) : Write.Text("r") + Number(line.A) + Write.Text("_") + Number(line.B);

    /// <summary>Bytes that rows write, and what functions give.</summary>
    static Write Written(Ref<Instruction> line) => line.Do switch
    {
        Act.WriteText => Write.Text("w") + Number(line.A) + Write.Text(".Constant(") + Of(line, 0) + Write.Text("u8)"),
        Act.WriteFixed => Write.Text("w") + Number(line.A) + Write.Text(".Fixed((ulong)") + Of(line, 0) + Write.Text(", ") + Number(line.B) + Write.Text(")"),
        Act.WriteSigned => Write.Text("w") + Number(line.A) + Write.Text(".Signed(") + Of(line, 0) + Write.Text(")"),
        Act.WriteUnsigned => Write.Text("w") + Number(line.A) + Write.Text(".Unsigned(") + Of(line, 0) + Write.Text(")"),
        Act.WriteRange => Write.Text("w") + Number(line.A) + Write.Text(".Range(") + (line.From == Primitive.U8 ? Write.Text("c.Bytes(") + Number(line.B) + Write.Text(")") : Column(line.B))
            + Write.Text(", ") + Of(line, 0) + Write.Text(", ") + Of(line, 1) + Write.Text(")"),
        Act.Return => Write.Text("return ") + Of(line, 0),
        _ => Write.Text("goto Next"),
    };

    // Several rows at once. Each number has 32 bits, and a bool is all ones or zero.

    static Write Vector(Ref<Instruction> line) =>
        line.Do is >= Act.VectorAll ? Compacted(line)
        : line.Do == Act.VectorStore
            ? Texts.Indent(line.Depth) + Write.Text("(") + Of(line, 0) + (line.Kind == Primitive.Bool ? Write.Text(" & global::System.Numerics.Vector<int>.One).CopyTo(") : Write.Text(").CopyTo(")) + Column(line.A) + Write.Text(", i);\n")
            : Texts.Indent(line.Depth) + Write.Text("var ") + Name(line) + Write.Text(" = ") + VectorValue(line) + Write.Text(";\n");

    /// <summary>What is kept of several rows. Whether a row is cannot be foreseen, and nothing here depends on that but where the next ones go.</summary>
    static Write Compacted(Ref<Instruction> line) => Texts.Indent(line.Depth) + line.Do switch
    {
        Act.VectorAll => Write.Text("var kept = global::System.Numerics.Vector<int>.AllBitsSet;\n"),
        Act.VectorKeep => Write.Text("kept &= ") + Of(line, 0) + Write.Text(";\n"),
        Act.VectorGrow => Write.Text("if (made") + ResultNumber(line) + Write.Text(" > ") + ResultName(line) + Write.Text(".Size - global::System.Numerics.Vector<int>.Count) { ") + ResultName(line) + Write.Text(".Grow(made") + ResultNumber(line)
            + Write.Text("); made") + ResultNumber(line) + Write.Text(" = ") + ResultName(line) + Write.Text(".Count; "),
        Act.VectorPut => Write.Text("global::Canopy.Cpu.Compacting.Put(") + ResultColumn(line) + Write.Text(", made") + ResultNumber(line) + Write.Text(", ") + Of(line, 0)
            + (line.Kind == Primitive.Bool ? Write.Text(" & global::System.Numerics.Vector<int>.One, ") : Write.Text(", ")) + Kept(line, 1) + Write.Text(");\n"),
        _ => Write.Text("made") + ResultNumber(line) + Write.Text(" += global::Canopy.Cpu.Compacting.CountOf(") + Kept(line, 0) + Write.Text(");\n"),
    };

    /// <summary>Which rows are kept: those that an operand says, or that all conditions so far do.</summary>
    static Write Kept(Ref<Instruction> line, int operand) => line.Operands.At(operand) is null ? Write.Text("kept") : Of(line, operand);

    static Write VectorValue(Ref<Instruction> line) => line.Do switch
    {
        Act.VectorLoad => (line.Kind == Primitive.Bool ? Write.Text("~global::System.Numerics.Vector.Equals(") : Write.Nothing)
            + (line.From == Primitive.U8 ? Write.Text("global::Canopy.Cpu.CpuColumns.Widen(") : Write.Text("new global::System.Numerics.Vector<int>(")) + Column(line.A) + Write.Text(", i)")
            + (line.Kind == Primitive.Bool ? Write.Text(", global::System.Numerics.Vector<int>.Zero)") : Write.Nothing),
        Act.VectorRowCount => Write.Text("new global::System.Numerics.Vector<int>(c.Rows(") + Number(line.A) + Write.Text("))"),
        Act.VectorChoose => Write.Text("global::System.Numerics.Vector.ConditionalSelect(") + Of(line, 0) + Write.Text(", ") + Of(line, 1) + Write.Text(", ") + Of(line, 2) + Write.Text(")"),
        Act.VectorUnary => (UnaryKind)line.A == UnaryKind.Not ? Write.Text("~") + Of(line, 0)
            : BeforeFitted(line.Kind) + ((UnaryKind)line.A == UnaryKind.Negate ? Write.Text("global::System.Numerics.Vector<int>.Zero - ") : Write.Text("~")) + Of(line, 0) + AfterFitted(line.Kind),
        Act.VectorBinary => VectorBinary(line, (BinaryKind)line.A),
        Act.VectorConvert => line.From == Primitive.Bool ? Of(line, 0) + Write.Text(" & global::System.Numerics.Vector<int>.One")
            : line.Kind == Primitive.Bool ? Write.Text("~global::System.Numerics.Vector.Equals(") + Of(line, 0) + Write.Text(", global::System.Numerics.Vector<int>.Zero)")
            : BeforeFitted(line.Kind) + Of(line, 0) + AfterFitted(line.Kind),
        Act.VectorWord => line.From switch
        {
            Primitive.Bool => Of(line, 0) + Write.Text(" & global::System.Numerics.Vector<int>.One"),
            Primitive.U8 or Primitive.U16 or Primitive.U32 => Of(line, 0),
            _ => Of(line, 0) + Write.Text(" ^ new global::System.Numerics.Vector<int>(int.MinValue)"),
        },
        _ => Of(line, 0),
    };

    static Write VectorBinary(Ref<Instruction> line, BinaryKind kind) => kind switch
    {
        BinaryKind.Equal => Write.Text("global::System.Numerics.Vector.Equals(") + Of(line, 0) + Write.Text(", ") + Of(line, 1) + Write.Text(")"),
        BinaryKind.NotEqual => Write.Text("~global::System.Numerics.Vector.Equals(") + Of(line, 0) + Write.Text(", ") + Of(line, 1) + Write.Text(")"),
        BinaryKind.And or BinaryKind.Or or BinaryKind.Xor => Of(line, 0) + Between(kind, line.Kind) + Of(line, 1),
        BinaryKind.Add or BinaryKind.Subtract or BinaryKind.Multiply => BeforeFitted(line.Kind) + Of(line, 0) + Between(kind, line.Kind) + Of(line, 1) + AfterFitted(line.Kind),
        _ => line.From == Primitive.U32
            ? Write.Text("global::System.Numerics.Vector.AsVectorInt32(global::System.Numerics.Vector.") + Comparing(kind) + Write.Text("(global::System.Numerics.Vector.AsVectorUInt32(") + Of(line, 0)
                + Write.Text("), global::System.Numerics.Vector.AsVectorUInt32(") + Of(line, 1) + Write.Text(")))")
            : Write.Text("global::System.Numerics.Vector.") + Comparing(kind) + Write.Text("(") + Of(line, 0) + Write.Text(", ") + Of(line, 1) + Write.Text(")"),
    };

    static Write Comparing(BinaryKind kind) => kind switch
    {
        BinaryKind.Less => Write.Text("LessThan"),
        BinaryKind.LessOrEqual => Write.Text("LessThanOrEqual"),
        BinaryKind.Greater => Write.Text("GreaterThan"),
        BinaryKind.GreaterOrEqual => Write.Text("GreaterThanOrEqual"),
        BinaryKind.Min => Write.Text("Min"),
        _ => Write.Text("Max"),
    };

    // The low bits of 32, as the number that they are in a smaller type.

    static Write BeforeFitted(Primitive kind) => kind switch
    {
        Primitive.I8 or Primitive.I16 => Write.Text("global::System.Numerics.Vector.ShiftRightArithmetic(global::System.Numerics.Vector.ShiftLeft("),
        Primitive.U8 or Primitive.U16 => Write.Text("("),
        _ => Write.Nothing,
    };

    static Write AfterFitted(Primitive kind) => kind switch
    {
        Primitive.I8 => Write.Text(", 24), 24)"),
        Primitive.I16 => Write.Text(", 16), 16)"),
        Primitive.U8 => Write.Text(") & new global::System.Numerics.Vector<int>(255)"),
        Primitive.U16 => Write.Text(") & new global::System.Numerics.Vector<int>(65535)"),
        _ => Write.Nothing,
    };

    // Kernels and functions.

    static Write Head(Ref<Instruction> line) => line.Do switch
    {
        Act.Declare => Texts.Indent(line.Depth) + Texts.Keyword(line.Kind) + Write.Text(" ") + Name(line) + Write.Text(";\n"),
        Act.Leb => Texts.Indent(line.Depth) + Write.Text("var ") + Name(line) + Write.Text(" = global::Canopy.Cpu.Leb128.") + (line.A == 1 ? Write.Text("Signed(") : Write.Text("Unsigned(")) + Of(line, 0) + Write.Text(");\n"),
        Act.VectorRows => Texts.Indent(line.Depth) + Write.Text("var rows = new global::System.Numerics.Vector<int>(i) + global::System.Numerics.Vector<int>.Indices;\n"),
        Act.Kernel => Texts.Indent(line.Depth) + Write.Text("static void K") + Number(line.A) + Write.Text("(global::Canopy.Cpu.CpuColumns c, int from, int to, global::Canopy.Cpu.CpuRows o)") + BeginMethod(line.Depth),
        Act.EndOfKernel => Texts.End(line.Depth + 2) + Texts.End(line.Depth),
        Act.Function => Texts.Indent(line.Depth) + Write.Text("static ") + (line.B == 1 ? Write.Text("void") : Texts.Keyword(line.Kind)) + FunctionName(line)
            + (line.B == 1 ? Write.Text(", global::Canopy.Cpu.CpuBytes w0") : Write.Nothing),
        Act.FunctionOfSeveral => Texts.Indent(line.Depth) + Write.Text("static ("),
        Act.FirstKind => Texts.Keyword(line.Kind),
        Act.NextKind => Write.Text(", ") + Texts.Keyword(line.Kind),
        Act.EndOfKinds => Write.Text(")") + FunctionName(line),
        Act.Parameter => Write.Text(", ") + Texts.Keyword(line.Kind) + Write.Text(" ") + Of(line, 0),
        Act.EndOfParameters => Write.Text(")") + BeginMethod(line.Depth),
        Act.NameColumn => Texts.Indent(line.Depth) + Write.Text("var ") + Column(line.A) + Write.Text(" = ") + Accessor(line.From) + Write.Text("(") + Number(line.A) + Write.Text(");\n"),
        Act.NameIndex => Texts.Indent(line.Depth) + Write.Text("var x") + Number(line.A) + Write.Text(" = c.Index(") + Number(line.A) + Write.Text(");\n"),
        Act.NewSums => Texts.Indent(line.Depth) + Write.Text("var ") + Name(line) + Write.Text(" = new global::Canopy.Cpu.Sums(") + Column(line.A) + Write.Text(", o.IsShared);\n"),
        Act.NewArray => Texts.Indent(line.Depth) + Write.Text("var ") + Name(line) + Write.Text(" = new int[") + Number(line.A) + Write.Text("];\n"),
        _ => Texts.Indent(line.Depth) + Of(line, 0) + Write.Text(".Finish();\n"),
    };

    static Write FunctionName(Ref<Instruction> line) => Write.Text(" F") + Number(line.A) + Write.Text("(global::Canopy.Cpu.CpuColumns c");

    static Write BeginMethod(int depth) => Texts.Begin(depth) + Texts.Indent(depth + 2) + Write.Text("unchecked") + Texts.Begin(depth + 2);

    /// <summary>What goes over rows, and what kernels are given and give back.</summary>
    static Write Frame(Ref<Instruction> line) => line.Do switch
    {
        Act.FromFirst => Texts.Indent(line.Depth) + Write.Text("var i = from;\n"),
        Act.OverVectors => Texts.Indent(line.Depth) + Write.Text("for (; i <= to - global::System.Numerics.Vector<int>.Count; i += global::System.Numerics.Vector<int>.Count)") + Texts.Begin(line.Depth),
        Act.OverRest => Texts.Indent(line.Depth) + Write.Text("for (; i < to; i++)") + Texts.Begin(line.Depth),
        Act.OverAll => Texts.Indent(line.Depth) + Write.Text("for (var i = from; i < to; i++)") + Texts.Begin(line.Depth),
        Act.NextLabel => Texts.Indent(line.Depth) + Write.Text("Next:;\n"),
        Act.NameBefore => Texts.Indent(line.Depth) + Write.Text("var before = 0;\n") + Texts.Indent(line.Depth) + Write.Text("int end;\n"),
        Act.NameNumber => Texts.Indent(line.Depth) + Write.Text("var number = 0;\n"),
        Act.EndOfPart => Texts.Indent(line.Depth) + Write.Text("end = global::System.Math.Min(to - before, c.Rows(") + Number(line.A) + Write.Text("));\n"),
        Act.OverPart => Texts.Indent(line.Depth) + Write.Text("for (var i = global::System.Math.Max(from - before, 0); i < end; i++)") + Texts.Begin(line.Depth),
        Act.NextPart => Texts.Indent(line.Depth) + Write.Text("before += c.Rows(") + Number(line.A) + Write.Text(");\n"),
        Act.AddNumber => Texts.Indent(line.Depth) + Write.Text("if (number != 0) global::System.Threading.Interlocked.Add(ref ") + Column(line.A) + Write.Text("[") + Number(line.B) + Write.Text("], number);\n")
            + Texts.Indent(line.Depth) + Write.Text("number = 0;\n"),
        Act.NameRows => Texts.Indent(line.Depth) + Write.Text("var n") + Number(line.A) + Write.Text(" = c.Rows(") + Number(line.B) + Write.Text(");\n"),
        Act.TakeFact => Texts.Indent(line.Depth) + Write.Text("while (o.Spread.Left > 0 && o.Spread.Take(out var fact, out var row))") + Texts.Begin(line.Depth)
            + Texts.Indent(line.Depth + 1) + Write.Text("switch (fact)") + Texts.Begin(line.Depth + 1),
        Act.OfFact => Texts.Indent(line.Depth) + Write.Text("case ") + Number(line.A) + Write.Text(":\n"),
        Act.OwnRow => Texts.Indent(line.Depth) + Write.Text("{\n") + Texts.Indent(line.Depth + 1) + Write.Text("var at = row;\n") + Texts.Indent(line.Depth + 1) + Write.Text("o.Spread.Left--;\n"),
        Act.OverMembers => Texts.Indent(line.Depth) + Write.Text("for (int at = ") + Column(line.A) + Write.Text("[row], end = ") + Column(line.A) + Write.Text("[row + 1]; at < end; at++)") + Texts.Begin(line.Depth)
            + Texts.Indent(line.Depth + 1) + Write.Text("o.Spread.Left--;\n"),
        Act.NameMember => Texts.Indent(line.Depth) + Write.Text("var i = ") + Member(line.A) + Write.Text(";\n"),
        Act.ReachMember => Texts.Indent(line.Depth) + Write.Text("o.Spread.Reach(c") + Of(line, 0) + Write.Text(", n") + Of(line, 0) + Write.Text(", ") + Number(line.B) + Write.Text(", ") + Member(line.A) + Write.Text(");\n"),
        Act.NameOnly => Texts.Indent(line.Depth) + Write.Text("var o") + Number(line.B) + Write.Text(" = o.") + Storage(line.From) + Write.Text("(") + Number(line.B) + Write.Text(");\n"),
        Act.NoneMade => Texts.Indent(line.Depth) + Write.Text("var made = 0;\n"),
        Act.GiveMade => Texts.Indent(line.Depth) + Write.Text("o.Count = made;\n"),
        Act.NameWritten => Texts.Indent(line.Depth) + Write.Text("var w") + Number(line.A) + Write.Text(" = o.Written[") + Number(line.A) + Write.Text("];\n"),
        Act.NameResult => Texts.Indent(line.Depth) + Write.Text("var r") + Number(line.A) + Write.Text(" = o.Results[") + Number(line.A) + Write.Text("];\n")
            + Texts.Indent(line.Depth) + Write.Text("var made") + Number(line.A) + Write.Text(" = 0;\n"),
        Act.NameMade => Texts.Indent(line.Depth) + Write.Text("var ") + ResultColumn(line) + Write.Text(" = ") + ResultName(line) + Write.Text(".") + Storage(line.From) + Write.Text("(") + Number(line.B) + Write.Text(");\n"),
        Act.GiveResult => Texts.Indent(line.Depth) + ResultName(line) + Write.Text(".Count = made") + Number(line.A) + Write.Text(";\n"),
        Act.IfFirst => Texts.Indent(line.Depth) + Write.Text("if (from == 0)") + Texts.Begin(line.Depth),
        Act.TakeCarried => Texts.Indent(line.Depth) + Write.Text("var s") + Number(line.A) + Write.Text(" = ") + BeforeUnpacked(line.Kind) + Write.Text("o.Carried[") + Number(line.A) + Write.Text("]") + AfterUnpacked(line.Kind) + Write.Text(";\n"),
        _ => Texts.Indent(line.Depth) + Write.Text("o.Carried[") + Number(line.A) + Write.Text("] = ") + (line.Kind == Primitive.Bool ? Of(line, 0) + Write.Text(" ? 1L : 0L") : Write.Text("(long)") + Of(line, 0)) + Write.Text(";\n"),
    };

    static Write Member(int members) => members < 0 ? Write.Text("row") : Column(members) + Write.Text("[at]");

    // What is carried from rows to rows is a number.

    static Write BeforeUnpacked(Primitive kind) => kind == Primitive.Bool ? Write.Nothing : Cast(kind);

    static Write AfterUnpacked(Primitive kind) => kind == Primitive.Bool ? Write.Text(" != 0") : Write.Nothing;

    /// <summary>What goes over trees.</summary>
    static Write Tree(Ref<Instruction> line) => line.Do switch
    {
        Act.ClimbInOrder => InOrder(line.Depth) + Texts.Indent(line.Depth + 2) + Write.Text("var up = ") + Column(line.A) + Write.Text("[i];\n"),
        Act.StateOfParent => Texts.Indent(line.Depth) + Write.Text("var s") + Number(line.A) + Write.Text(" = up < 0 ? ") + Of(line, 0) + Write.Text(" : ") + Known(line) + Write.Text("[up]") + AfterUnpacked(line.Kind) + Write.Text(";\n"),
        Act.StateAbove => Texts.Indent(line.Depth) + Write.Text("var s") + Number(line.A) + Write.Text(" = above < 0 ? ") + Of(line, 0) + Write.Text(" : ") + Known(line) + Write.Text("[above]") + AfterUnpacked(line.Kind) + Write.Text(";\n"),
        Act.StateOfChild => Texts.Indent(line.Depth) + Write.Text("var a") + Number(line.A) + Write.Text(" = ") + Known(line) + Write.Text("[child]") + AfterUnpacked(line.Kind) + Write.Text(";\n"),
        Act.ClimbUp => EndInOrder(line.Depth) + ClimbUp(line),
        Act.AlongPath => Texts.Indent(line.Depth) + Write.Text("while (length > 0)") + Texts.Begin(line.Depth) + Texts.Indent(line.Depth + 1) + Write.Text("var i = path[--length];\n"),
        Act.EndOfClimb => Texts.Indent(line.Depth) + Write.Text("global::System.Threading.Volatile.Write(ref ") + Column(line.B) + Write.Text("[i], 1);\n") + Texts.End(line.Depth - 1) + Texts.End(line.Depth - 2),
        Act.AscendFrom => Texts.Indent(line.Depth) + Write.Text("var solved = 0;\n") + Texts.Indent(line.Depth) + Write.Text("for (var first = from; first < to; first++)") + Texts.Begin(line.Depth)
            + Texts.Indent(line.Depth + 1) + Write.Text("if (") + Column(line.A) + Write.Text("[first] != ") + Column(line.A) + Write.Text("[first + 1]) continue;\n")
            + Texts.Indent(line.Depth + 1) + Write.Text("for (var i = first; i >= 0;)") + Texts.Begin(line.Depth + 1),
        Act.OverChildren => Texts.Indent(line.Depth) + Write.Text("for (var j = ") + Column(line.A) + Write.Text("[i]; j < ") + Column(line.A) + Write.Text("[i + 1]; j++)") + Texts.Begin(line.Depth)
            + Texts.Indent(line.Depth + 1) + Write.Text("var child = ") + Column(line.B) + Write.Text("[j];\n"),
        Act.BeginState => Texts.Indent(line.Depth) + Write.Text("var s") + Number(line.A) + Write.Text(" = ") + Of(line, 0) + Write.Text(";\n"),
        Act.KeepState => Texts.Indent(line.Depth) + Write.Text("s") + Number(line.A) + Write.Text(" = ") + Of(line, 0) + Write.Text(";\n"),
        Act.EndOfAscend => EndOfAscend(line),
        Act.NameCombined => Texts.Indent(line.Depth) + Write.Text("global::System.ReadOnlySpan<byte> combined = [") + Of(line, 0) + Write.Text("];\n"),
        Act.RiseInOrder => InOrder(line.Depth) + Texts.Indent(line.Depth + 2) + Write.Text("var state = ") + Column(line.A) + Write.Text("[i];\n"),
        Act.GiveToParent => Texts.Indent(line.Depth) + Write.Text("var up = ") + Column(line.A) + Write.Text("[i];\n")
            + Texts.Indent(line.Depth) + Write.Text("if (up >= 0) ") + Column(line.B) + Write.Text("[up] = combined[") + Column(line.B) + Write.Text("[up] << 3 | ") + Of(line, 0) + Write.Text("];\n"),
        Act.RiseUp => EndInOrder(line.Depth) + RiseUp(line),
        _ => Texts.Indent(line.Depth) + Write.Text("solved++;\n") + Texts.Indent(line.Depth) + Write.Text("if (") + Column(line.A) + Write.Text("[i] >= 0) rising.Give(") + Column(line.A) + Write.Text("[i], ") + Of(line, 0) + Write.Text(");\n")
            + Texts.End(line.Depth - 1) + Write.Text("\n") + Texts.Indent(line.Depth - 1) + Write.Text("o.Count = solved;\n"),
    };

    static Write Known(Ref<Instruction> line) => BeforeUnpacked(line.Kind) + Column(line.B);

    /// <summary>Where parents come before all their children, or after them, one core goes over the rows once.</summary>
    static Write InOrder(int depth) =>
        Texts.Indent(depth) + Write.Text("if (o.Direction != 0)") + Texts.Begin(depth)
        + Texts.Indent(depth + 1) + Write.Text("for (var (i, last) = o.Direction > 0 ? (from, to) : (to - 1, from - 1); i != last; i += o.Direction)") + Texts.Begin(depth + 1);

    static Write EndInOrder(int depth) => Texts.End(depth + 1) + Write.Text("\n") + Texts.Indent(depth + 1) + Write.Text("return;\n") + Texts.End(depth) + Write.Text("\n");

    /// <summary>Finds the way from a row to the first above it that is done.</summary>
    static Write ClimbUp(Ref<Instruction> line) =>
        Texts.Indent(line.Depth) + Write.Text("var path = new int[64];\n")
        + Texts.Indent(line.Depth) + Write.Text("for (var start = from; start < to; start++)") + Texts.Begin(line.Depth)
        + Texts.Indent(line.Depth + 1) + Write.Text("var above = start;\n")
        + Texts.Indent(line.Depth + 1) + Write.Text("var length = 0;\n")
        + Texts.Indent(line.Depth + 1) + Write.Text("while (above >= 0 && global::System.Threading.Volatile.Read(ref ") + Column(line.B) + Write.Text("[above]) == 0)") + Texts.Begin(line.Depth + 1)
        + Texts.Indent(line.Depth + 2) + Write.Text("if (length == path.Length)") + Texts.Begin(line.Depth + 2)
        + Texts.Indent(line.Depth + 3) + Write.Text("if (length > ") + Column(line.B) + Write.Text(".Length) { o.Count = 1; return; }\n")
        + Texts.Indent(line.Depth + 3) + Write.Text("global::System.Array.Resize(ref path, 2 * length);\n")
        + Texts.End(line.Depth + 2) + Write.Text("\n")
        + Texts.Indent(line.Depth + 2) + Write.Text("path[length++] = above;\n")
        + Texts.Indent(line.Depth + 2) + Write.Text("above = ") + Column(line.A) + Write.Text("[above];\n")
        + Texts.Indent(line.Depth + 2) + Write.Text("if (length < o.Furthest) continue;\n\n")
        + Texts.Indent(line.Depth + 2) + Write.Text("o.IsLeft = true;\n")
        + Texts.Indent(line.Depth + 2) + Write.Text("return;\n")
        + Texts.End(line.Depth + 1) + Write.Text("\n")
        + Texts.Indent(line.Depth + 1) + Write.Text("if (length == 0) continue;\n");

    /// <summary>Goes on with the parent if this was the last child that it waited for.</summary>
    static Write EndOfAscend(Ref<Instruction> line) =>
        Texts.End(line.Depth + 2) + Write.Text("\n")
        + Texts.Indent(line.Depth + 2) + Write.Text("solved++;\n")
        + Texts.Indent(line.Depth + 2) + Write.Text("i = ") + Column(line.A) + Write.Text("[i];\n")
        + Texts.Indent(line.Depth + 2) + Write.Text("if (i >= 0 && (o.IsShared ? global::System.Threading.Interlocked.Decrement(ref ") + Column(line.B) + Write.Text("[i]) : --") + Column(line.B) + Write.Text("[i]) != 0) break;\n")
        + Texts.End(line.Depth + 1) + Texts.End(line.Depth) + Write.Text("\n")
        + Texts.Indent(line.Depth) + Write.Text("o.Count = solved;\n");

    static Write RiseUp(Ref<Instruction> line) =>
        Texts.Indent(line.Depth) + Write.Text("var rising = new global::Canopy.Cpu.Rising(") + Column(line.A) + Write.Text(", combined, o.IsShared);\n")
        + Texts.Indent(line.Depth) + Write.Text("var (first, solved) = (from, 0);\n")
        + Texts.Indent(line.Depth) + Write.Text("while (true)") + Texts.Begin(line.Depth)
        + Texts.Indent(line.Depth + 1) + Write.Text("var i = rising.Take();\n")
        + Texts.Indent(line.Depth + 1) + Write.Text("if (i < 0)") + Texts.Begin(line.Depth + 1)
        + Texts.Indent(line.Depth + 2) + Write.Text("while (first < to && ") + Column(line.A) + Write.Text("[first] != ") + Number(line.B) + Write.Text(") first++;\n")
        + Texts.Indent(line.Depth + 2) + Write.Text("if (first < to) i = first++;\n")
        + Texts.Indent(line.Depth + 2) + Write.Text("else if (rising.Drain()) continue;\n")
        + Texts.Indent(line.Depth + 2) + Write.Text("else break;\n")
        + Texts.End(line.Depth + 1) + Write.Text("\n")
        + Texts.Indent(line.Depth + 1) + Write.Text("var state = ") + Column(line.A) + Write.Text("[i] & 7;\n");
}

/// <summary>Writes the kernels of the CPU back end.</summary>
[Pipeline(Inputs = [typeof(Instruction), typeof(Operand), typeof(byte)], Stages = [typeof(CpuCode)], Outputs = [])]
public static partial class CpuWriting;
