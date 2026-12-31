using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The kernels of the CPU back end, as C#.

static class CpuCode
{
    static bool IsStatement(Act act) => act is >= Act.Forever and <= Act.Continue;

    static bool IsValue(Act act) => act is Act.Copy or Act.Vary or >= Act.Load and <= Act.LoadArray;

    static bool IsVector(Act act) => act is >= Act.VectorCopy and <= Act.VectorMade or Act.VectorTogether;

    static bool IsPiece(Act act) => act is >= Act.Has and <= Act.OverSet or Act.HasAny;

    static bool IsStored(Act act) => act is >= Act.Store and <= Act.CountMade or Act.PutTogether;

    /// <summary>What a place of a kernel says, or a line of the body that belongs there.</summary>
    internal static Write Text(Ref<Filled> place, Ref<Instruction> line) => place.Spot.Filling switch
    {
        // Arrays and sums are made before the first row.
        Filling.Lines => line.Do is Act.NewArray or Act.MeetNew ? Write.Nothing
            : place.Spot.Outer == Role.Direct ? Direct(place, line, place.Spot.Depth + line.Depth)
            : place.Spot.Outer == Role.Group ? Grouped(place, line, place.Spot.Depth + line.Depth)
            : place.Spot.Outer == Role.Look ? Looked(place, line, place.Spot.Depth + line.Depth)
            : place.Spot.Outer == Role.Sample ? Sampled(place, line, place.Spot.Depth + line.Depth)
            : place.Spot.Outer != Role.Ahead ? Code(line, place.Spot.Depth + line.Depth)
            : Asked(place, line, place.Spot.Depth + line.Depth),
        Filling.Before => line.Do == Act.NewArray ? Texts.Indent(place.Spot.Depth) + Write.Text("var ") + Name(line) + Write.Text(" = new int[") + Number(line.A) + Write.Text("];\n")
            : line.Do == Act.MeetNew ? Texts.Indent(place.Spot.Depth) + Write.Text("var ") + Name(line) + Write.Text(" = new global::Canopy.Cpu.Meeting(") + Number(line.A) + Write.Text(");\n")
            : line.Do == Act.AddTo ? Texts.Indent(place.Spot.Depth) + Write.Text("var ") + Name(line) + Write.Text(" = new global::Canopy.Cpu.Sums(") + Column(line.A) + Write.Text(", o.IsShared, to - from);\n")
            : line.Do == Act.PutTogether && line.B >= 2 ? Begun(line, place.Spot.Depth)
            : line.Do == Act.PutTogether && line.B == 0 ? Texts.Indent(place.Spot.Depth) + Write.Text("var ") + Name(line) + (line.A == 1 ? Write.Text(" = 0L;") : line.A == 2 ? Write.Text(" = long.MaxValue;") : Write.Text(" = long.MinValue;"))
                + Write.Text("\n") + Texts.Indent(place.Spot.Depth) + Write.Text("var ") + Name(line) + Write.Text("_made = 0L;\n")
            : Write.Nothing,
        Filling.After => line.Do == Act.AddTo ? Texts.Indent(place.Spot.Depth) + Name(line) + Write.Text(".Finish();\n")
            : line.Do == Act.PutTogether && line.B >= 2 ? Ended(line, place.Spot.Depth)
            : line.Do == Act.PutTogether && line.B == 0 ? Texts.Indent(place.Spot.Depth) + Write.Text("if (") + Name(line) + Write.Text("_made != 0) o.AddTotal(") + Name(line) + Write.Text(", ") + Name(line) + Write.Text("_made") + Key(line, 1) + Key(line, 2) + Key(line, 3) + Write.Text(");\n")
            : Write.Nothing,
        _ => Write.Bytes(place.Spot.Text) + Fill(place),
    };

    /// <summary>
    /// A line of a body as it is done for rows ahead: the lines up to the end of the first lookup, which asks the cache for where the rows of its
    /// key are instead of looking there. A row that a test leaves out asks for nothing.
    /// </summary>
    static Write Asked(Ref<Filled> place, Ref<Instruction> line, int depth) =>
        place.Of is not { } body || body.AheadEnd is not { } end || body.Lines.IndexOf(line) > body.Lines.IndexOf(end) ? Write.Nothing
        : line.Do == Act.Place ? Texts.Indent(depth) + Write.Text("x") + Number(line.A) + (place.Item == 0 ? Write.Text(".Ask(c") + Number(line.A) + Write.Text(".Numbers") : Write.Text(".AskMembers(c") + Number(line.A) + Write.Text(".Numbers, c") + Number(body.AheadMembers ?? 0))
            + Write.Text(", ")
        : Code(line, depth);

    /// <summary>A line of a body as it is done to know which list a row keeps: the lines up to the end of the lookup that finds it, whose place is written down.</summary>
    static Write Grouped(Ref<Filled> place, Ref<Instruction> line, int depth) =>
        place.Of is not { } body || body.KeptEnd is not { } end || body.KeptLookup is not { } first || body.Lines.IndexOf(line) > body.Lines.IndexOf(end) ? Write.Nothing
        : line == end ? Write.Text(");\n") + Texts.Indent(depth) + Write.Text("places[i] = ") + Name(first) + Write.Text(";\n")
        : Code(line, depth);

    /// <summary>The same for the first lookup, before what is done with what it finds.</summary>
    static Write Looked(Ref<Filled> place, Ref<Instruction> line, int depth) =>
        place.Of is not { } body || body.AheadEnd is not { } end || body.FirstDoing is not { } first || body.Lines.IndexOf(line) > body.Lines.IndexOf(end) ? Write.Nothing
        : line == end ? Write.Text(");\n") + Texts.Indent(depth) + Write.Text("places[i - from] = ") + Name(first) + Write.Text(";\n")
        : line == first ? Let(line, depth) + Write.Text("keys.Place(")
        : Code(line, depth);

    /// <summary>The same for some rows, of which those are counted that find one.</summary>
    static Write Sampled(Ref<Filled> place, Ref<Instruction> line, int depth) =>
        place.Of is not { } body || body.AheadEnd is not { } end || body.Lines.IndexOf(line) > body.Lines.IndexOf(end) ? Write.Nothing
        : line == end ? Write.Text(")) found++;\n")
        : line.Do == Act.Place ? Texts.Indent(depth) + Write.Text("if (x") + Number(line.A) + Write.Text(".IsThere(c") + Number(line.A) + Write.Text(".Numbers, c") + Number(body.AheadMembers ?? 0) + Write.Text(", ")
        : Code(line, depth);

    /// <summary>
    /// A line of a body whose first lookup has keys of one word. What finds their rows is a local, which knows how: where the rows of a place begin, which of them has the
    /// key, and which row that is.
    /// </summary>
    static Write Direct(Ref<Filled> place, Ref<Instruction> line, int depth) =>
        place.Of is not { } body || body.FirstDoing is not { } first ? Code(line, depth)
        : line == first ? Let(line, depth) + Write.Text("keys.PlaceAt(i - from, ")
        // Where a row makes one at most there is room for all of the loop before it begins.
        : line.Do == Act.Grow && body.Whole is { } kernel && !kernel.MakesSeveral ? Texts.Indent(depth) + Write.Text("if (!TKeys.IsOne)\n") + Code(line, depth + 1)
        : line == body.FoundLoop ? Texts.Indent(depth) + Write.Text("for (var ") + Of(line, 0) + Write.Text(" = ") + Write.Text("keys.First(") + Name(first) + Write.Text(", ") + Of(line, 1) + Write.Text("); ")
            + Write.Text("keys.IsBefore(") + Of(line, 0) + Write.Text(", ") + Of(line, 2) + Write.Text("); ") + Of(line, 0) + Write.Text(" = ") + Write.Text("keys.After(") + Of(line, 0) + Write.Text("))\n")
        : line.Do == Act.Load && line.B == 0 && line.A == first.A ? Let(line, depth) + Write.Text("keys.Start(") + Of(line, 0) + Write.Text(");\n")
        : line.Do == Act.HasKey && line.A == first.A ? Let(line, depth) + Write.Text("keys.Has(") + Of(line, 0)
        : line.Do == Act.HasAny && line.A == first.A ? Let(line, depth) + Write.Text("keys.HasAny(") + Of(line, 0)
        : line.Do == Act.RowOf && line.A == first.A ? Let(line, depth) + Write.Text("keys.Row(") + Of(line, 0) + Write.Text(");\n")
        : Code(line, depth);

    static Write Code(Ref<Instruction> line, int depth) =>
        IsStatement(line.Do) ? Texts.Indent(depth) + Statement(line, Target.Cpu) + Write.Text("\n")
        : IsValue(line.Do) ? Let(line, depth) + Value(line) + Write.Text(";\n")
        : IsVector(line.Do) ? Vector(line, depth)
        : IsPiece(line.Do) ? Piece(line, depth)
        : IsStored(line.Do) ? Stored(line, depth)
        : line.Do is >= Act.WriteText and <= Act.StopRow ? Texts.Indent(depth) + Written(line) + Write.Text(";\n")
        : Other(line, depth);

    static Write Other(Ref<Instruction> line, int depth) => line.Do switch
    {
        Act.Declare => Texts.Indent(depth) + Texts.Keyword(line.Kind) + Write.Text(" ") + Name(line) + Write.Text(";\n"),
        Act.Leb => Texts.Indent(depth) + Write.Text("var ") + Name(line) + Write.Text(" = global::Canopy.Cpu.Leb128.") + (line.A == 1 ? Write.Text("Signed(") : Write.Text("Unsigned(")) + Of(line, 0) + Write.Text(");\n"),
        _ => Texts.Indent(depth) + Write.Text("var rows = new global::System.Numerics.Vector<int>(i) + global::System.Numerics.Vector<int>.Indices;\n"),
    };

    /// <summary>What an operand is called.</summary>
    static Write Of(Ref<Instruction> line, int number) => line.Operands.At(number) is { } operand ? Constants.Of(operand, Target.Cpu, IsVector(line.Do)) : Write.Nothing;

    static Write Of(Ref<Instruction> line, int number, Target target) => line.Operands.At(number) is { } operand ? Constants.Of(operand, target, false) : Write.Nothing;

    static Write Name(Ref<Instruction> line) => Write.Bytes(line.Result);

    static Write Let(Ref<Instruction> line, int depth) => Texts.Indent(depth) + Texts.Keyword(line.Kind) + Write.Text(" ") + Name(line) + Write.Text(" = ");

    internal static Write Statement(Ref<Instruction> line, Target target) => line.Do switch
    {
        Act.Forever => Write.Text("while (true) {"),
        Act.BreakUnless => Write.Text("if (!(") + Of(line, 0, target) + Write.Text(")) { break; }"),
        Act.SkipUnless => Write.Text("if (!(") + Of(line, 0, target) + (line.A == 1 || target == Target.Cpu ? Write.Text(")) { continue; }") : Write.Text(")) { return; }")),
        Act.SetArray => Of(line, 0, target) + Write.Text("[") + Of(line, 1, target) + Write.Text("] = ") + Of(line, 2, target) + Write.Text(";"),
        Act.Set => Of(line, 0, target) + Write.Text(" = ") + Of(line, 1, target) + Write.Text(";"),
        Act.If => Write.Text("if (") + Of(line, 0, target) + Write.Text(")"),
        Act.Else => Write.Text("else"),
        Act.Begin => Write.Text("{"),
        Act.End => Write.Text("}"),
        Act.IfBegin => Write.Text("if (") + Of(line, 0, target) + Write.Text(") {"),
        Act.ElseBegin => Write.Text("} else {"),
        Act.UnlessBegin => Write.Text("if (!") + Of(line, 0, target) + Write.Text(") {"),
        Act.OverRows => Write.Text("for (var ") + Of(line, 0, target) + Write.Text(" = ") + Of(line, 1, target) + Write.Text("; ") + Of(line, 0, target) + Write.Text(" < ") + Of(line, 2, target) + Write.Text("; ") + Of(line, 0, target) + Write.Text("++)"),
        Act.OverCount => Write.Text("for (var ") + Of(line, 0, target) + Write.Text(" = 0; ") + Of(line, 0, target) + Write.Text(" < ") + Of(line, 1, target) + Write.Text("; ") + Of(line, 0, target) + Write.Text("++) {"),
        Act.MeetSide => Of(line, 0, target) + Write.Text(".Side(") + Number(line.A) + Write.Text(", ") + Column(line.B) + Write.Text(", ") + Of(line, 1, target) + Write.Text(", ") + Of(line, 2, target) + Write.Text(");"),
        Act.MeetKeep => Of(line, 0, target) + Write.Text(".Keep(") + Number(line.A) + Write.Text(", ") + Column(line.B) + Write.Text(", ") + Of(line, 1, target) + Write.Text(", ") + Of(line, 2, target) + Write.Text(");"),
        Act.OverMeet => Write.Text("while (") + Of(line, 0, target) + Write.Text(".Next())"),
        Act.Break => Write.Text("break;"),
        _ => Write.Text("continue;"),
    };

    // Values.

    static bool IsInList(Ref<Instruction> line) => line.Operands.At(0) is { } place && place.By == OperandForm.Member;

    static Write Value(Ref<Instruction> line) => line.Do switch
    {
        Act.Load when line.B == 0 && IsInList(line) => BeforeLoaded(line.Kind, line.From) + Write.Text("global::Canopy.Cpu.CpuColumns.InList(") + Column(line.A) + Write.Text(", ") + Of(line, 0) + Write.Text(")") + AfterLoaded(line.Kind),
        Act.Load => BeforeLoaded(line.Kind, line.From) + (line.B == 0 ? Write.Nothing : Write.Text("global::Canopy.Cpu.CpuColumns.At(")) + (line.B == 2 ? Accessor(line.From) + Write.Text("(") + Number(line.A) + Write.Text(")") : Column(line.A))
            + (line.B == 0 ? Write.Text("[") + Of(line, 0) + Write.Text("]") : Write.Text(", ") + Of(line, 0) + Write.Text(")")) + AfterLoaded(line.Kind),
        Act.RowCount => Write.Text("c.Rows(") + Number(line.A) + Write.Text(")"),
        Act.Choose => Write.Text("(") + Of(line, 0) + Write.Text(" ? ") + Of(line, 1) + Write.Text(" : ") + Of(line, 2) + Write.Text(")"),
        Act.Unary => Unary(line),
        Act.Binary => Binary(line),
        Act.Convert => line.From switch
        {
            Primitive.Bool => Cast(line.Kind) + Write.Text("(") + Of(line, 0) + Write.Text(" ? 1 : 0)"),
            Primitive.F32 or Primitive.F64 => FromFloating(line),
            Primitive.I64 or Primitive.U64 => FromLong(line),
            _ => line.Kind == Primitive.Bool ? Of(line, 0) + Write.Text(" != 0") : Cast(line.Kind) + Of(line, 0),
        },
        Act.Word => Word(line),
        Act.HasBit => Write.Text("global::Canopy.Cpu.CpuColumns.HasBit(") + Column(line.A) + Write.Text(", ") + Of(line, 0) + Write.Text(")"),
        Act.IsSampled => Write.Text("global::Canopy.Cpu.CpuColumns.IsSampled(") + Of(line, 0) + Write.Text(")"),
        Act.Await => Write.Text("global::Canopy.Cpu.CpuColumns.Await(") + Column(line.A) + Write.Text(", ") + Of(line, 0) + Write.Text(")"),
        Act.TakeOne => Write.Text("global::System.Threading.Interlocked.Decrement(ref ") + Column(line.A) + Write.Text("[") + Of(line, 0) + Write.Text("]) + 1"),
        Act.RowOf => Write.Text("x") + Number(line.A) + Write.Text(".Row(") + Column(line.B) + Write.Text(", ") + Of(line, 0) + Write.Text(")"),
        Act.MeetFrom => Of(line, 0) + Write.Text(".From(") + Number(line.A) + Write.Text(")"),
        Act.MeetTo => Of(line, 0) + Write.Text(".To(") + Number(line.A) + Write.Text(")"),
        Act.MeetCount => Of(line, 0) + Write.Text(".Count()"),
        Act.MeetLook => Of(line, 0) + Write.Text(".Look(") + Number(line.A) + Write.Text(", ") + Column(line.B) + Write.Text(", ") + Of(line, 1) + Write.Text(", ") + Of(line, 2) + Write.Text(")"),
        Act.LoadArray => Of(line, 0) + Write.Text("[") + Of(line, 1) + Write.Text("]"),
        _ => Of(line, 0),
    };

    /// <summary>A number with a fraction, converted. To a whole one it goes through the runtime, which gives .NET's everywhere.</summary>
    static Write FromFloating(Ref<Instruction> line) => line.Kind switch
    {
        Primitive.F32 or Primitive.F64 => Cast(line.Kind) + Of(line, 0),
        Primitive.Bool => Of(line, 0) + Write.Text(" != 0"),
        Primitive.U32 => Write.Text("global::Canopy.Cpu.Casts.ToUInt32(") + Of(line, 0) + Write.Text(")"),
        Primitive.I64 => Write.Text("global::Canopy.Cpu.Casts.ToInt64(") + Of(line, 0) + Write.Text(")"),
        Primitive.U64 => Write.Text("global::Canopy.Cpu.Casts.ToUInt64(") + Of(line, 0) + Write.Text(")"),
        _ => Cast(line.Kind) + Write.Text("global::Canopy.Cpu.Casts.ToInt32(") + Of(line, 0) + Write.Text(")"),
    };

    /// <summary>A whole number of 64 bits, converted. To a <see cref="float"/> it goes through the runtime, like the other way.</summary>
    static Write FromLong(Ref<Instruction> line) => line.Kind switch
    {
        Primitive.Bool => Of(line, 0) + Write.Text(" != 0"),
        Primitive.F32 => Write.Text("global::Canopy.Cpu.Casts.ToSingle(") + Of(line, 0) + Write.Text(")"),
        _ => Cast(line.Kind) + Of(line, 0),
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
    static Write Piece(Ref<Instruction> line, int depth) => line.Do switch
    {
        Act.Has => Let(line, depth) + Write.Text("c.Has(") + Number(line.A),
        Act.Call => Texts.Indent(depth) + Write.Text("var ") + Name(line) + Write.Text(" = F") + Number(line.A) + Write.Text("(c"),
        Act.Place => Let(line, depth) + Write.Text("x") + Number(line.A) + Write.Text(".Place("),
        Act.HasKey => Let(line, depth) + Write.Text("x") + Number(line.A) + Write.Text(".Has(") + Column(line.B) + Write.Text(", ") + Of(line, 0),
        Act.HasAny => Let(line, depth) + Write.Text("x") + Number(line.A) + Write.Text(".HasAny(c") + Number(line.A) + Write.Text(", ") + Column(line.B) + Write.Text(", ") + Of(line, 0),
        Act.FirstKey => Let(line, depth) + Write.Text("x") + Number(line.A) + Write.Text(".First(") + Column(line.B) + Write.Text(", "),
        Act.AfterKey => Let(line, depth) + Write.Text("x") + Number(line.A) + Write.Text(".After(") + Column(line.B) + Write.Text(", "),
        Act.WriteCall => Texts.Indent(depth) + Write.Text("F") + Number(line.A) + Write.Text("(c, w") + Number(line.B),
        Act.ReturnAll => Texts.Indent(depth) + Write.Text("return ("),
        Act.FirstOperand => Of(line, 0),
        Act.NextOperand => Write.Text(", ") + Of(line, 0),
        Act.FirstWord => Write.Text("(int)") + Of(line, 0),
        Act.NextWord => Write.Text(", (int)") + Of(line, 0),
        Act.EndOfCall => Write.Text(");\n"),
        Act.Bucket => Let(line, depth) + Write.Text("global::Canopy.Cpu.CpuColumns.Bucket("),
        Act.Hash => Write.Text("global::Canopy.Cpu.CpuColumns.Hash("),
        Act.NoHash => Write.Text("0u"),
        Act.Hashed => Write.Text(", (int)") + Of(line, 0) + Write.Text(")"),
        Act.EndOfBucket => Write.Text(", ") + Of(line, 0) + Write.Text(");\n"),
        Act.OverChain => Texts.Indent(depth) + Write.Text("for (var ") + Name(line) + Write.Text(" = ") + Column(line.A) + Write.Text("[global::Canopy.Cpu.CpuColumns.Slot("),
        Act.EndOfChain => Write.Text(", ") + Column(line.A) + Write.Text(".Length)]; ") + Name(line) + Write.Text(" >= 0; ") + Name(line) + Write.Text(" = ") + Column(line.B) + Write.Text("[") + Name(line) + Write.Text("])\n"),
        _ => Texts.Indent(depth) + Write.Text("for (var ") + Name(line) + Write.Text(" = ") + Of(line, 0) + Write.Text("; ") + Name(line) + Write.Text(" >= 0; ") + Name(line) + Write.Text(" = ")
            + (line.B == 0 ? Write.Nothing : Of(line, 1) + Write.Text(" ? ") + Name(line) + Write.Text(" + 1 < ") + Of(line, 2) + Write.Text(" ? ") + Name(line) + Write.Text(" + 1 : -1 : "))
            + Column(line.A) + Write.Text("[") + Name(line) + Write.Text("])\n"),
    };

    // A total of a pass that has a fixed key: what it is so far, of how many rows, and the same for several rows at once. The last operand says whether a row counts.

    static Write Sum(Ref<Instruction> line) => Write.Text("sum") + Number(line.B - 2);

    static Write Counts(Ref<Instruction> line) => Of(line, line.Operands.Count - 1);

    /// <summary>Whether every row adds the same, as where they are counted. Then only that is done.</summary>
    static bool OnlyCounts(Ref<Instruction> line) => line.A == 1 && line.Operands.At(0) is { } value && value.By is OperandForm.Number or OperandForm.Written;

    static Write Begun(Ref<Instruction> line, int depth) =>
        Texts.Indent(depth) + Write.Text("var ") + Sum(line) + (line.A == 1 ? Write.Text(" = 0L;\n") : line.A == 2 ? Write.Text(" = long.MaxValue;\n") : Write.Text(" = long.MinValue;\n"))
        + Texts.Indent(depth) + Write.Text("var ") + Sum(line) + Write.Text("_made = 0L;\n")
        + Texts.Indent(depth) + Write.Text("var ") + Sum(line) + Write.Text("_counts = global::System.Numerics.Vector<int>.Zero;\n")
        + (OnlyCounts(line) ? Write.Nothing : Texts.Indent(depth) + Write.Text("var ") + Sum(line)
            + (line.A == 1 ? Write.Text("_all = global::System.Numerics.Vector<long>.Zero;\n")
                : line.A == 2 ? Write.Text("_all = new global::System.Numerics.Vector<int>(int.MaxValue);\n") : Write.Text("_all = new global::System.Numerics.Vector<int>(int.MinValue);\n")));

    static Write Ended(Ref<Instruction> line, int depth) =>
        (OnlyCounts(line)
            ? Texts.Indent(depth) + Write.Text("global::Canopy.Cpu.Compacting.Count(ref ") + Sum(line) + Write.Text("_made, ") + Sum(line) + Write.Text("_counts);\n")
                + Texts.Indent(depth) + Sum(line) + Write.Text(" = ") + AsStored(line, 0, true) + Write.Text(" * ") + Sum(line) + Write.Text("_made;\n")
            : Texts.Indent(depth) + Write.Text("global::Canopy.Cpu.Compacting.") + (line.A == 1 ? Write.Text("Add(ref ") : line.A == 2 ? Write.Text("Lower(ref ") : Write.Text("Raise(ref ")) + Sum(line)
                + Write.Text(", ref ") + Sum(line) + Write.Text("_made, ") + Sum(line) + Write.Text("_all, ") + Sum(line) + Write.Text("_counts);\n"))
        + Texts.Indent(depth) + Write.Text("if (") + Sum(line) + Write.Text("_made != 0) r") + Number(line.B - 2) + Write.Text(".AddTotal(") + Sum(line) + Write.Text(", ") + Sum(line) + Write.Text("_made")
        + KeyOf(line, 1) + KeyOf(line, 2) + KeyOf(line, 3) + Write.Text(");\n");

    /// <summary>One row. A mask leaves out what does not count: of a choice the runtime makes a branch, and a wrong guess for every fourth row took ten times as long as all else.</summary>
    static Write Masked(Ref<Instruction> line, int depth) =>
        Texts.Indent(depth) + Write.Text("var ") + Sum(line) + Write.Text("_is = -(") + Counts(line) + Write.Text(" ? 1L : 0L);\n")
        + (OnlyCounts(line) ? Write.Nothing : Texts.Indent(depth) + Sum(line)
        + (line.A == 1 ? Write.Text(" += ") + AsStored(line, 0, true) + Write.Text(" & ") + Sum(line) + Write.Text("_is;\n")
            : (line.A == 2 ? Write.Text(" = global::System.Math.Min(") : Write.Text(" = global::System.Math.Max(")) + Sum(line) + Write.Text(", (") + AsStored(line, 0, true) + Write.Text(" & ") + Sum(line)
                + (line.A == 2 ? Write.Text("_is) | (long.MaxValue & ~") : Write.Text("_is) | (long.MinValue & ~")) + Sum(line) + Write.Text("_is));\n")))
        + Texts.Indent(depth) + Sum(line) + Write.Text("_made -= ") + Sum(line) + Write.Text("_is;\n");

    /// <summary>Several rows at once.</summary>
    static Write Several(Ref<Instruction> line) =>
        (OnlyCounts(line) ? Write.Nothing
            : Sum(line) + (line.A == 1 ? Write.Text("_all += global::Canopy.Cpu.Compacting.Widened(") : line.A == 2 ? Write.Text("_all = global::Canopy.Cpu.Compacting.Lower(") + Sum(line) + Write.Text("_all, ")
                : Write.Text("_all = global::Canopy.Cpu.Compacting.Raise(") + Sum(line) + Write.Text("_all, "))
            + Of(line, 0) + Write.Text(", ") + Counts(line) + Write.Text("); "))
        + Sum(line) + Write.Text("_counts -= ") + Counts(line) + Write.Text(";\n");

    /// <summary>The same where the last operand is no number of the key but whether a row counts.</summary>
    static Write KeyOf(Ref<Instruction> line, int operand) => line.B >= 2 && operand == line.Operands.Count - 1 ? Write.Nothing : Key(line, operand);

    /// <summary>A number of the key of the one row that all become, if it has so many.</summary>
    static Write Key(Ref<Instruction> line, int operand) => line.Operands.At(operand) is null ? Write.Nothing : Write.Text(", (long)") + Of(line, operand);

    /// <summary>What keeps the total of a row: it is written into the column after those of the key.</summary>
    static Write Together(Ref<Instruction> line) => Write.Text("k") + Number(line.Operands.Count - 1);

    static Write RowKey(Ref<Instruction> line, int operand, int depth) =>
        line.Operands.At(operand) is null ? Write.Nothing : Texts.Indent(depth) + Write.Text("k") + Number(operand - 1) + Write.Text(" = (long)") + Of(line, operand) + Write.Text(";\n");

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

    static Write Stored(Ref<Instruction> line, int depth) => line.Do switch
    {
        Act.Store when line.B == 2 => Texts.Indent(depth) + Row(line) + Write.Text(" = (byte)(") + AsStored(line, 1, false) + Write.Text(");\n"),
        Act.Store => Texts.Indent(depth) + Row(line) + Write.Text(" = ") + AsStored(line, 1, line.B == 1) + Write.Text(";\n"),
        Act.SetOne => Texts.Indent(depth) + Row(line) + Write.Text(" = 1;\n"),
        Act.Mark => Texts.Indent(depth) + Write.Text("if (") + Row(line) + Write.Text(" == 0) ") + Row(line) + Write.Text(" = 1;\n"),
        Act.ClaimOne => Texts.Indent(depth) + Write.Text("if (!global::Canopy.Cpu.CpuColumns.Claim(ref ") + Row(line) + Write.Text(", ") + AsStored(line, 1, line.B == 1) + Write.Text(", o.IsShared)) c.Problem = ") + Of(line, 2)
            + Write.Text(";\n"),
        Act.Claim => Texts.Indent(depth) + Write.Text("if (global::Canopy.Cpu.CpuColumns.Begin(ref ") + Row(line) + Write.Text(", o.IsShared)) { "),
        Act.ClaimColumn => Row(line) + Write.Text(" = ") + AsStored(line, 1, line.B == 1) + Write.Text("; "),
        Act.EndOfClaim => Write.Text("global::System.Threading.Volatile.Write(ref ") + Row(line) + Write.Text(", 1); }\n"),
        Act.ElseClaimed => Texts.Indent(depth) + Write.Text("else if ("),
        Act.Differs => Row(line) + Write.Text(" != (") + AsStored(line, 1, line.B == 1) + Write.Text(")"),
        Act.NextDiffers => Write.Text(" || ") + Row(line) + Write.Text(" != (") + AsStored(line, 1, line.B == 1) + Write.Text(")"),
        Act.EndOfDiffers => Write.Text(") c.Problem = ") + Of(line, 0) + Write.Text(";\n"),
        Act.Lower => Texts.Indent(depth) + Write.Text("if (") + Of(line, 1) + Write.Text(" < (uint)") + Row(line) + Write.Text(") global::Canopy.Cpu.CpuColumns.Lower(ref ") + Row(line) + Write.Text(", ") + Of(line, 1)
            + Write.Text(", o.IsShared);\n"),
        Act.Raise => Texts.Indent(depth) + Write.Text("if (") + Of(line, 1) + Write.Text(" > (uint)") + Row(line) + Write.Text(") global::Canopy.Cpu.CpuColumns.Raise(ref ") + Row(line) + Write.Text(", ") + Of(line, 1)
            + Write.Text(", o.IsShared);\n"),
        Act.Reach => Texts.Indent(depth) + Write.Text("if (") + Of(line, 0) + Write.Text(") o.Spread.Reach(") + Spread(line) + Write.Text(");\n"),
        Act.SpreadLower => Texts.Indent(depth) + Write.Text("if (") + Of(line, 0) + Write.Text(") o.Spread.Lower(") + Spread(line) + Write.Text(", c") + Of(line, 3) + Write.Text(", ") + Of(line, 2) + Write.Text(");\n"),
        Act.SpreadRaise => Texts.Indent(depth) + Write.Text("if (") + Of(line, 0) + Write.Text(") o.Spread.Raise(") + Spread(line) + Write.Text(", c") + Of(line, 3) + Write.Text(", ") + Of(line, 2) + Write.Text(");\n"),
        Act.Start => Texts.Indent(depth) + Write.Text("if (") + Of(line, 0) + Write.Text(") o.Spread.Start(") + Of(line, 1) + Write.Text(", ") + Of(line, 2) + Write.Text(", (uint)") + Of(line, 3) + Write.Text(");\n"),
        Act.AddTo => Texts.Indent(depth) + Name(line) + Write.Text(".Add(") + Of(line, 0) + Write.Text(", ") + Of(line, 1) + Write.Text(");\n"),
        Act.PutTogether when line.B >= 2 => Masked(line, depth),
        // The last operand of a row is its total, and the others are what its key is, which all its matches have.
        Act.PutTogether when line.B == 1 => Texts.Indent(depth) + Together(line) + Write.Text(" = ")
            + (line.A == 1 ? Together(line) + Write.Text(" + ") + AsStored(line, 0, true)
                : Write.Text("matches == 0 ? ") + AsStored(line, 0, true) + (line.A == 2 ? Write.Text(" : global::System.Math.Min(") : Write.Text(" : global::System.Math.Max(")) + Together(line) + Write.Text(", ") + AsStored(line, 0, true) + Write.Text(")"))
            + Write.Text(";\n") + RowKey(line, 1, depth) + RowKey(line, 2, depth) + RowKey(line, 3, depth) + Texts.Indent(depth) + Write.Text("matches++;\n"),
        Act.PutTogether => Texts.Indent(depth) + Name(line) + Write.Text(" = ")
            + (line.A == 1 ? Name(line) + Write.Text(" + ") + AsStored(line, 0, true) : (line.A == 2 ? Write.Text("global::System.Math.Min(") : Write.Text("global::System.Math.Max(")) + Name(line) + Write.Text(", ") + AsStored(line, 0, true) + Write.Text(")"))
            + Write.Text(";\n") + Texts.Indent(depth) + Name(line) + Write.Text("_made++;\n"),
        Act.CountRow => Texts.Indent(depth) + Write.Text("if (") + Of(line, 0) + Write.Text(") number++;\n"),
        Act.Grow => Texts.Indent(depth) + Write.Text("if (made") + ResultNumber(line) + Write.Text(" == ") + ResultName(line) + Write.Text(".Size) { ") + ResultName(line) + Write.Text(".Grow(); ")
            // Where rows are folded, there are fewer of them afterwards.
            + Write.Text("made") + ResultNumber(line) + Write.Text(" = ") + ResultName(line) + Write.Text(".Count; "),
        Act.GrowColumn => ResultColumn(line) + Write.Text(" = ") + ResultName(line) + Write.Text(".") + Storage(line.From) + Write.Text("(") + Number(line.B) + Write.Text("); "),
        Act.EndOfGrow => Write.Text("}\n"),
        Act.StoreMade => Texts.Indent(depth) + ResultColumn(line) + Write.Text("[made") + ResultNumber(line) + Write.Text("] = ") + AsStored(line, 0, line.From == Primitive.I64) + Write.Text(";\n"),
        _ => Texts.Indent(depth) + Write.Text("made") + ResultNumber(line) + (line.Operands.At(0) is null ? Write.Text("++;\n") : Write.Text(" += ") + Of(line, 0) + Write.Text(" ? 1 : 0;\n")),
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

    static Write Vector(Ref<Instruction> line, int depth) =>
        line.Do is >= Act.VectorKeep ? Compacted(line, depth)
        : line.Do == Act.VectorStore && line.B == 2
            ? Texts.Indent(depth) + Write.Text("global::Canopy.Cpu.CpuColumns.Narrow(") + Of(line, 0) + (line.Kind == Primitive.Bool ? Write.Text(" & global::System.Numerics.Vector<int>.One, ") : Write.Text(", ")) + Column(line.A) + Write.Text(", i);\n")
        : line.Do == Act.VectorStore
            ? Texts.Indent(depth) + Write.Text("(") + Of(line, 0) + (line.Kind == Primitive.Bool ? Write.Text(" & global::System.Numerics.Vector<int>.One).CopyTo(") : Write.Text(").CopyTo(")) + Column(line.A) + Write.Text(", i);\n")
            : Texts.Indent(depth) + Write.Text("var ") + Name(line) + Write.Text(" = ") + VectorValue(line) + Write.Text(";\n");

    /// <summary>What is kept of several rows. Whether a row is cannot be foreseen, and nothing here depends on that but where the next ones go.</summary>
    static Write Compacted(Ref<Instruction> line, int depth) => Texts.Indent(depth) + line.Do switch
    {
        Act.VectorKeep => Write.Text("kept &= ") + Of(line, 0) + Write.Text(";\n"),
        Act.VectorGrow => Write.Text("if (made") + ResultNumber(line) + Write.Text(" > ") + ResultName(line) + Write.Text(".Size - global::System.Numerics.Vector<int>.Count) { ") + ResultName(line) + Write.Text(".Grow(made") + ResultNumber(line)
            + Write.Text("); made") + ResultNumber(line) + Write.Text(" = ") + ResultName(line) + Write.Text(".Count; "),
        Act.VectorPut => Write.Text("global::Canopy.Cpu.Compacting.Put(") + ResultColumn(line) + Write.Text(", made") + ResultNumber(line) + Write.Text(", ") + Of(line, 0)
            + (line.Kind == Primitive.Bool ? Write.Text(" & global::System.Numerics.Vector<int>.One, ") : Write.Text(", ")) + Kept(line, 1) + Write.Text(");\n"),
        Act.VectorTogether => Several(line),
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
            : line.Kind == Primitive.I64 ? Of(line, 0)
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
        BinaryKind.ShiftLeft or BinaryKind.ShiftRight or BinaryKind.ShiftRightUnsigned =>
            Write.Text("global::System.Numerics.Vector.") + (kind == BinaryKind.ShiftLeft ? Write.Text("ShiftLeft(") : kind == BinaryKind.ShiftRight && line.Kind == Primitive.I32 ? Write.Text("ShiftRightArithmetic(") : Write.Text("ShiftRightLogical("))
                + Of(line, 0) + Write.Text(", (int)") + (line.Operands.At(1) is { } far ? Constants.Of(far, Target.Cpu, false) : Write.Nothing) + Write.Text(" & 31)"),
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

    // Frames.

    static Write Fill(Ref<Filled> place) => place.Spot.Filling switch
    {
        Filling.Number or Filling.Kernel => Number(place.Value),
        Filling.Column => Column(place.Value),
        Filling.Rows => Write.Text("c.Rows(") + Number(place.Value) + Write.Text(")"),
        Filling.Stored => Storage(StoredAs(place)),
        Filling.Kind => place.Of is { } of ? Texts.Keyword(of.Kind) : Write.Nothing,
        Filling.Text => place.Of is { } of && of.Texts.At(place.Spot.Field) is { } text ? Constants.Of(text, Target.Cpu, false) : Write.Nothing,
        Filling.Declare => Declare(place),
        _ => Write.Nothing,
    };

    static Primitive StoredAs(Ref<Filled> place) => place.Kernel.In.Columns.At(place.Value) is { } column ? column.Kind : Primitive.I32;

    static Write Declare(Ref<Filled> place) =>
        Texts.Indent(place.Spot.Depth) + Write.Text("var ") + Column(place.Value) + Write.Text(" = ")
        + (place.Kernel.In.Columns.At(place.Value) is { } column && column.IsIndex
            ? Write.Text("c.Starts(") + Number(place.Value) + Write.Text(");\n")
                + Texts.Indent(place.Spot.Depth) + Write.Text("var x") + Number(place.Value) + Write.Text(" = c.Index(") + Number(place.Value) + Write.Text(");\n")
            : Accessor(StoredAs(place)) + Write.Text("(") + Number(place.Value) + Write.Text(");\n"));
}
