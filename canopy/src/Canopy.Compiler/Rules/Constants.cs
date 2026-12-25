using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>What the text and the number of an operand say.</summary>
public enum OperandForm
{
    /// <summary>The text is all of it.</summary>
    Text,

    /// <summary>The number is what it is. One with a fraction is given as its bits, and true is 1.</summary>
    Number,

    /// <summary>Where a row is among all that wait for the same.</summary>
    Member,

    /// <summary>The row whose list the kernel around this goes through.</summary>
    Walked,

    /// <summary>One of several values that a function gave. The text is what they are called together.</summary>
    Item,

    /// <summary>The number of the row, or what the numbers of the rows are called where there are several.</summary>
    Row, Rows,

    /// <summary>One of how many bytes and the words with them, that a function gave. The text is what they are called together.</summary>
    Part,

    // What is read from the plan before it is written: a text that it says, or a number that is written there.
    Said, Written,
}

/// <summary>What operands are called, and how numbers are written, in the language of each back end.</summary>
static class Constants
{
    public static Write Of(Ref<Operand> operand, Target target, bool isVector) => operand.By switch
    {
        OperandForm.Text => Write.Bytes(operand.Text),
        OperandForm.Row => Write.Text("i"),
        OperandForm.Rows => Write.Text("rows"),
        OperandForm.Part => Write.Bytes(operand.Text) + (operand.Number == 0 ? Write.Text(".size") : operand.Number == 1 ? Write.Text(".first") : operand.Number == 2 ? Write.Text(".second") : Write.Text(".third")),
        OperandForm.Number => isVector ? OfVector(operand.Kind, operand.Number)
            : target switch { Target.Cpu => OfCpu(operand.Kind, operand.Number), Target.Cuda => OfCuda(operand.Kind, operand.Number), _ => OfWebGpu(operand.Kind, operand.Number) },
        OperandForm.Member => target switch { Target.Cpu => Write.Text("at"), Target.Cuda => Write.Text("(int)place"), _ => Write.Text("bitcast<i32>(place)") },
        OperandForm.Walked => target switch { Target.Cpu => Write.Text("row"), Target.Cuda => Write.Text("(int)row"), _ => Write.Text("bitcast<i32>(row)") },
        _ => Write.Bytes(operand.Text) + (target == Target.Cpu ? Write.Text(".Item") + Texts.Decimal((int)operand.Number + 1) : Write.Text(".v") + Texts.Decimal((int)operand.Number)),
    };

    static Write Digit(int number) => Write.Byte((byte)(48 + number % 10));

    static Write Three(int number) => Digit(number / 100) + Digit(number / 10) + Digit(number);

    static Write Nine(ulong number) => Three((int)(number / 1_000_000 % 1_000)) + Three((int)(number / 1_000 % 1_000)) + Three((int)(number % 1_000));

    static Write Whole(ulong number) =>
        number < 1_000_000_000 ? Texts.Decimal((int)number)
        : number < 1_000_000_000_000_000_000 ? Texts.Decimal((int)(number / 1_000_000_000)) + Nine(number)
        : Texts.Decimal((int)(number / 1_000_000_000_000_000_000)) + Nine(number / 1_000_000_000) + Nine(number);

    static Write Signed(long number) => number < 0 ? Write.Text("-") + Whole((ulong)(-(number + 1)) + 1) : Whole((ulong)number);

    static Write Truth(long number) => number == 0 ? Write.Text("false") : Write.Text("true");

    static bool IsSmall(Primitive kind) => kind is Primitive.I8 or Primitive.I16 or Primitive.I32;

    static Write OfCpu(Primitive kind, long number) => kind switch
    {
        Primitive.Bool => Truth(number),
        Primitive.F32 => number == 0 ? Write.Text("0f") : Write.Text("global::System.BitConverter.UInt32BitsToSingle(") + Whole((uint)number) + Write.Text("u)"),
        Primitive.F64 => number == 0 ? Write.Text("0d") : Write.Text("global::System.BitConverter.UInt64BitsToDouble(") + Whole((ulong)number) + Write.Text("ul)"),
        Primitive.U32 => Whole((uint)number) + Write.Text("u"),
        Primitive.U64 => Whole((ulong)number) + Write.Text("ul"),
        Primitive.I32 => number == int.MinValue ? Write.Text("int.MinValue") : Between(number, false),
        Primitive.I64 => number == long.MinValue ? Write.Text("long.MinValue") : Between(number, true),
        Primitive.I8 => Write.Text("(sbyte)") + Between(number, false),
        Primitive.U8 => Write.Text("(byte)") + Between(number, false),
        Primitive.I16 => Write.Text("(short)") + Between(number, false),
        _ => Write.Text("(ushort)") + Between(number, false),
    };

    static Write Between(long number, bool isLong) =>
        (number < 0 ? Write.Text("(") : Write.Nothing) + Signed(number) + (isLong ? Write.Text("L") : Write.Nothing) + (number < 0 ? Write.Text(")") : Write.Nothing);

    /// <summary>The same number for several rows at once. Each has 32 bits, and a bool is all ones or zero.</summary>
    static Write OfVector(Primitive kind, long number) =>
        number == 0 ? Write.Text("global::System.Numerics.Vector<int>.Zero")
        : kind == Primitive.Bool ? Write.Text("global::System.Numerics.Vector<int>.AllBitsSet")
        : kind == Primitive.U32 ? Write.Text("new global::System.Numerics.Vector<int>(unchecked((int)") + Whole((uint)number) + Write.Text("u))")
        : Write.Text("new global::System.Numerics.Vector<int>(") + Signed(number) + Write.Text(")");

    static Write OfCuda(Primitive kind, long number) => kind switch
    {
        Primitive.Bool => Truth(number),
        Primitive.I64 => Signed(number) + Write.Text("l"),
        Primitive.U64 => Whole((ulong)number) + Write.Text("ul"),
        Primitive.F32 => Write.Text("as_float((uint)") + Whole((uint)number) + Write.Text("l)"),
        Primitive.F64 => Write.Text("as_double((ulong)") + Whole((ulong)number) + Write.Text("ul)"),
        _ => IsSmall(kind) ? Signed(number) : Whole((uint)number) + Write.Text("u"),
    };

    static Write OfWebGpu(Primitive kind, long number) =>
        kind == Primitive.Bool ? Truth(number)
        : IsSmall(kind)
            ? number == int.MinValue ? Write.Text("bitcast<i32>(0x80000000u)")
                : (number < 0 ? Write.Text("(") : Write.Nothing) + Signed(number) + Write.Text("i") + (number < 0 ? Write.Text(")") : Write.Nothing)
        : kind is Primitive.I64 or Primitive.U64 or Primitive.F64 ? Write.Text("vec2<u32>(") + Whole((uint)number) + Write.Text("u, ") + Whole((ulong)number >> 32) + Write.Text("u)")
        : Whole((uint)number) + Write.Text("u");
}
