using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>What everything that writes code writes.</summary>
static class Texts
{
    /// <summary>What comes before a line that is this deep.</summary>
    public static Write Indent(int depth) =>
        ((depth & 1) != 0 ? Write.Text("    ") : Write.Nothing) + ((depth & 2) != 0 ? Write.Text("        ") : Write.Nothing)
        + ((depth & 4) != 0 ? Write.Text("                ") : Write.Nothing) + ((depth & 8) != 0 ? Write.Text("                                ") : Write.Nothing)
        + ((depth & 16) != 0 ? Write.Text("                                                                ") : Write.Nothing)
        + (depth >= 32 ? Write.Text("                                                                                                                                ") : Write.Nothing) + (depth >= 64 ? Write.Text("                                                                                                                                ") : Write.Nothing);

    /// <summary>Ends a line that is this deep and begins what it holds.</summary>
    public static Write Begin(int depth) => Write.Text("\n") + Indent(depth) + Write.Text("{\n");

    /// <summary>A whole line that ends what was begun.</summary>
    public static Write End(int depth) => Indent(depth) + Write.Text("}\n");

    /// <summary>A number that is not below zero.</summary>
    public static Write Decimal(int number) =>
        (number >= 1_000_000_000 ? Digit(number / 1_000_000_000) : Write.Nothing) + (number >= 100_000_000 ? Digit(number / 100_000_000) : Write.Nothing)
        + (number >= 10_000_000 ? Digit(number / 10_000_000) : Write.Nothing) + (number >= 1_000_000 ? Digit(number / 1_000_000) : Write.Nothing)
        + (number >= 100_000 ? Digit(number / 100_000) : Write.Nothing) + (number >= 10_000 ? Digit(number / 10_000) : Write.Nothing)
        + (number >= 1_000 ? Digit(number / 1_000) : Write.Nothing) + (number >= 100 ? Digit(number / 100) : Write.Nothing)
        + (number >= 10 ? Digit(number / 10) : Write.Nothing) + Digit(number);

    static Write Digit(int number) => Write.Byte((byte)(48 + number % 10));

    /// <summary>What C# calls the rows of a table.</summary>
    public static Write RowsOf(Ref<Declared> table) => table.IsBytes ? Write.Text("byte") : Write.Text("global::") + Write.Bytes(table.Name.Text);

    /// <summary>What C# calls a type.</summary>
    public static Write Keyword(Primitive primitive) => primitive switch
    {
        Primitive.Bool => Write.Text("bool"),
        Primitive.I8 => Write.Text("sbyte"),
        Primitive.U8 => Write.Text("byte"),
        Primitive.I16 => Write.Text("short"),
        Primitive.U16 => Write.Text("ushort"),
        Primitive.I32 => Write.Text("int"),
        Primitive.U32 => Write.Text("uint"),
        Primitive.I64 => Write.Text("long"),
        Primitive.U64 => Write.Text("ulong"),
        Primitive.F32 => Write.Text("float"),
        _ => Write.Text("double"),
    };

    public static Write NameOf(Combining combine) => combine switch
    {
        Combining.Any => Write.Text("Any"),
        Combining.All => Write.Text("All"),
        Combining.Min => Write.Text("Min"),
        Combining.Max => Write.Text("Max"),
        Combining.Union => Write.Text("Union"),
        Combining.Sum => Write.Text("Sum"),
        _ => Write.Text("Only"),
    };
}
