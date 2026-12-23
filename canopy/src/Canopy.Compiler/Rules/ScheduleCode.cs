namespace Canopy.Compiler.Rules;

// The classes that have what parallel back ends need to run a pipeline: its schedule for each of them, and their kernels.

/// <param name="Name">What the class is called.</param>
/// <param name="Depth">How deep it is in others.</param>
/// <param name="Kernels">A number for each kernel of the CPU.</param>
/// <param name="Assumes">What it takes for granted.</param>
/// <param name="Methods">The kernels of the CPU, as they are in the class.</param>
/// <param name="Parts">All parts of a schedule, which are the same for every one.</param>
[Table] public readonly partial record struct ProgramParts(
    Range<byte> Name, int Depth, Ref<Division> Cpu, Ref<Division> WebGpu, Ref<Division> Cuda, Range<NumberOf> Kernels, Range<AssumedTiling> Assumes, Range<TableUse> Inputs, Range<TableUse> Facts,
    Range<byte> Methods, Range<PartOf> Parts);

/// <summary>A pipeline divided into commands for one back end.</summary>
/// <param name="Packed">The kernels for a graphics card, packed as text.</param>
/// <param name="Columns">A letter for each column, which says how it is stored.</param>
/// <param name="Texts">What rows write that is always the same, as a literal of C#, or nothing.</param>
[Table] public readonly partial record struct Division(
    Range<byte> Packed, Range<byte> Columns, int Counts, Range<PlacedTable> Inputs, Range<PlacedTable> Facts, Range<PlacedRule> Rules, Range<Commanding> Commands, Range<byte> Texts);

/// <param name="Rows">Its row count.</param>
/// <param name="UnknownRows">For sets with a limit, how many are unknown.</param>
[Table] public readonly partial record struct PlacedTable(Ref<Declared> Table, bool IsOutput, int Rows, Range<NumberOf> Columns, int UnknownRows, Range<NumberOf> Unknown);

/// <param name="Bytes">The column of the bytes that it writes, or -1.</param>
/// <param name="Rounds">The row count that says how many rounds it took.</param>
/// <param name="Width">How many bytes a row has.</param>
/// <param name="Operation">What it became part of, or nothing.</param>
[Table] public readonly partial record struct PlacedRule(Ref<Name> Name, int Rows, int Bytes, int Rounds, int Width, int States, Range<byte> Operation);

[Table] public readonly partial record struct NumberOf(int Value);

/// <param name="Text">A command as C#.</param>
[Table] public readonly partial record struct Commanding(Range<byte> Text);

/// <summary>Where the starts and the counts of ranges are that cover a table, and that table, or -1 for the bytes.</summary>
[Table] public readonly partial record struct AssumedTiling(int Owner, int Column, int Table);

/// <summary>What a class has, in its order.</summary>
public enum Section { Head, Cpu, KernelNames, WebGpu, Cuda, Assumes, Tables, FactTables, Methods }

/// <summary>What a schedule has, in its order.</summary>
public enum SchedulePart { Packed, Open, Inputs, EndOfInputs, Facts, EndOfFacts, Rules, EndOfRules, Commands, End }

[Table] public readonly partial record struct PartOf(SchedulePart Part);

/// <summary>What is written for one of several, in its order: something before, its numbers, and so on.</summary>
public enum ItemStep { Begin, Numbers, Middle, MoreNumbers, End }

/// <summary>Where an input is that has no rows of its own.</summary>
[Fact(Combine.Min)] public readonly partial record struct BytesAt(Ref<ProgramParts> In, int Place);

/// <summary>Something that is written for a class.</summary>
[Fact(Combine.Any)] public readonly partial record struct SchedulePiece(
    Ref<ProgramParts> In, Section Section, SchedulePart Part, int Item, ItemStep Step, int Number, Ref<PlacedTable>? Table, Ref<NumberOf>? Value, Ref<PlacedRule>? Rule, Ref<Commanding>? Command, Ref<TableUse>? Use,
    Ref<AssumedTiling>? Tiling);

/// <summary>A back end's schedule in a class.</summary>
[Fact(Combine.Any)] public readonly partial record struct DivisionOf(Ref<ProgramParts> In, Section Section, Ref<Division> Division);

[Stage(Reads =
[
    typeof(ProgramParts), typeof(Division), typeof(PlacedTable), typeof(PlacedRule), typeof(NumberOf), typeof(Commanding), typeof(AssumedTiling), typeof(PartOf), typeof(TableUse), typeof(Declared), typeof(Name), typeof(byte),
])]
public static class ScheduleCode
{
    [Rule] static Facts<DivisionOf> Cpu(Table<ProgramParts> programs) => from one in programs.Rows select new DivisionOf(one, Section.Cpu, one.Cpu);

    [Rule] static Facts<DivisionOf> WebGpu(Table<ProgramParts> programs) => from one in programs.Rows select new DivisionOf(one, Section.WebGpu, one.WebGpu);

    [Rule] static Facts<DivisionOf> Cuda(Table<ProgramParts> programs) => from one in programs.Rows select new DivisionOf(one, Section.Cuda, one.Cuda);

    [Rule]
    static Facts<BytesAt> Bytes(Table<ProgramParts> programs) => from one in programs.Rows from use in one.Inputs.Rows where use.Table.IsBytes select new BytesAt(one, one.Inputs.IndexOf(use) ?? 0);

    // What there is once.

    [Rule] static Facts<SchedulePiece> Head(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.Head, SchedulePart.Packed, 0, ItemStep.Begin, 0, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> BeforeKernels(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.KernelNames, SchedulePart.Packed, -1, ItemStep.Begin, 0, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> AfterKernels(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.KernelNames, SchedulePart.Packed, one.Kernels.Count, ItemStep.End, 0, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> BeforeAssumed(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.Assumes, SchedulePart.Packed, -1, ItemStep.Begin, 0, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> AfterAssumed(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.Assumes, SchedulePart.Packed, one.Assumes.Count, ItemStep.End, 0, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> Methods(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.Methods, SchedulePart.Packed, 0, ItemStep.Begin, 0, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> OfSchedules(Table<DivisionOf> divisions) =>
        from one in divisions
        from part in one.In.Parts.Rows
        where part.Part is SchedulePart.Open or SchedulePart.EndOfInputs or SchedulePart.EndOfFacts or SchedulePart.EndOfRules or SchedulePart.End || (part.Part == SchedulePart.Packed && one.Section != Section.Cpu)
        select new SchedulePiece(one.In, one.Section, part.Part, 0, ItemStep.Begin, 0, null, null, null, null, null, null);

    // What there are several of.

    [Rule]
    static Facts<SchedulePiece> KernelNames(Table<ProgramParts> programs) =>
        from one in programs.Rows from kernel in one.Kernels.Rows select new SchedulePiece(one, Section.KernelNames, SchedulePart.Packed, one.Kernels.IndexOf(kernel) ?? 0, ItemStep.Numbers, 0, null, kernel, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> Tilings(Table<ProgramParts> programs) =>
        from one in programs.Rows from tiling in one.Assumes.Rows select new SchedulePiece(one, Section.Assumes, SchedulePart.Packed, one.Assumes.IndexOf(tiling) ?? 0, ItemStep.Numbers, 0, null, null, null, null, null, tiling);

    [Rule]
    static Facts<SchedulePiece> InputTables(Table<ProgramParts> programs) =>
        from one in programs.Rows from use in one.Inputs.Rows select new SchedulePiece(one, Section.Tables, SchedulePart.Packed, one.Inputs.IndexOf(use) ?? 0, ItemStep.Begin, 0, null, null, null, null, use, null);

    [Rule]
    static Facts<SchedulePiece> FactTables(Table<ProgramParts> programs) =>
        from one in programs.Rows from use in one.Facts.Rows select new SchedulePiece(one, Section.FactTables, SchedulePart.Packed, one.Facts.IndexOf(use) ?? 0, ItemStep.Begin, 0, null, null, null, null, use, null);

    [Rule]
    static Facts<SchedulePiece> Rules(Table<DivisionOf> divisions) =>
        from one in divisions from rule in one.Division.Rules.Rows select new SchedulePiece(one.In, one.Section, SchedulePart.Rules, one.Division.Rules.IndexOf(rule) ?? 0, ItemStep.Begin, 0, null, null, rule, null, null, null);

    [Rule]
    static Facts<SchedulePiece> Commands(Table<DivisionOf> divisions) =>
        from one in divisions from command in one.Division.Commands.Rows select new SchedulePiece(one.In, one.Section, SchedulePart.Commands, one.Division.Commands.IndexOf(command) ?? 0, ItemStep.Begin, 0, null, null, null, command, null, null);

    // A table is a name, its columns, and those of its unknown sets.

    [Rule]
    static Facts<Listed> PlacedInputs(Table<DivisionOf> divisions) =>
        from one in divisions from table in one.Division.Inputs.Rows select new Listed(one.In, one.Section, SchedulePart.Inputs, one.Division.Inputs.IndexOf(table) ?? 0, table);

    [Rule]
    static Facts<Listed> PlacedFacts(Table<DivisionOf> divisions) =>
        from one in divisions from table in one.Division.Facts.Rows select new Listed(one.In, one.Section, SchedulePart.Facts, one.Division.Facts.IndexOf(table) ?? 0, table);

    [Rule] static Facts<SchedulePiece> BeforeColumns(Table<Listed> tables) => from one in tables select new SchedulePiece(one.In, one.Section, one.Part, one.Item, ItemStep.Begin, 0, one.Table, null, null, null, null, null);

    [Rule] static Facts<SchedulePiece> BetweenColumns(Table<Listed> tables) => from one in tables select new SchedulePiece(one.In, one.Section, one.Part, one.Item, ItemStep.Middle, 0, one.Table, null, null, null, null, null);

    [Rule] static Facts<SchedulePiece> AfterColumns(Table<Listed> tables) => from one in tables select new SchedulePiece(one.In, one.Section, one.Part, one.Item, ItemStep.End, 0, one.Table, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> Columns(Table<Listed> tables) =>
        from one in tables from number in one.Table.Columns.Rows select new SchedulePiece(one.In, one.Section, one.Part, one.Item, ItemStep.Numbers, one.Table.Columns.IndexOf(number) ?? 0, one.Table, number, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> UnknownColumns(Table<Listed> tables) =>
        from one in tables from number in one.Table.Unknown.Rows select new SchedulePiece(one.In, one.Section, one.Part, one.Item, ItemStep.MoreNumbers, one.Table.Unknown.IndexOf(number) ?? 0, one.Table, number, null, null, null, null);

    // As C#.

    static Write Number(int number) => number < 0 ? Write.Text("-") + Texts.Decimal(-number) : Texts.Decimal(number);

    internal static Write Code(Ref<SchedulePiece> piece) =>
        piece.Table is { } table ? OfTable(piece, table)
        : piece.Rule is { } rule ? Texts.Indent(piece.In.Depth + 2) + Write.Text("new(\"") + Write.Bytes(rule.Name.Text) + Write.Text("\", ") + Number(rule.Rows) + Write.Text(", ") + Number(rule.Bytes) + Write.Text(", ") + Number(rule.Rounds)
            + Write.Text(", ") + Number(rule.Width) + Write.Text(", ") + Number(rule.States) + Write.Text(", \"") + Write.Bytes(rule.Operation) + Write.Text("\"),\n")
        : piece.Command is { } command ? Texts.Indent(piece.In.Depth + 2) + Write.Bytes(command.Text) + Write.Text(",\n")
        : piece.Use is { } use ? Texts.Indent(piece.In.Depth + 2) + OfUse(piece, use)
        : piece.Tiling is { } tiling ? (piece.Item > 0 ? Write.Text(", new(") : Write.Text("new(")) + Number(tiling.Owner) + Write.Text(", ") + Number(tiling.Column) + Write.Text(", ") + Number(tiling.Table) + Write.Text(")")
        : piece.Value is { } kernel ? (piece.Item > 0 ? Write.Text(", K") : Write.Text("K")) + Number(kernel.Value)
        : piece.Section switch
        {
            Section.Cpu => OfSchedule(piece, piece.In.Cpu),
            Section.WebGpu => OfSchedule(piece, piece.In.WebGpu),
            Section.Cuda => OfSchedule(piece, piece.In.Cuda),
            _ => OfClass(piece),
        };

    static Write OfTable(Ref<SchedulePiece> piece, Ref<PlacedTable> table) => piece.Step switch
    {
        ItemStep.Begin => Texts.Indent(piece.In.Depth + 2) + Write.Text("new(\"") + Write.Bytes(table.Table.Name.Text) + (table.IsOutput ? Write.Text("\", true, ") : Write.Text("\", false, ")) + Number(table.Rows) + Write.Text(", ["),
        ItemStep.Middle => Write.Text("], ") + Number(table.UnknownRows) + Write.Text(", ["),
        ItemStep.End => Write.Text("]),\n"),
        _ => (piece.Number > 0 ? Write.Text(", ") : Write.Nothing) + (piece.Value is { } number ? Number(number.Value) : Write.Nothing),
    };

    // The bytes have no number among the inputs.
    static Write OfUse(Ref<SchedulePiece> piece, Ref<TableUse> use) =>
        piece.Section == Section.FactTables ? Write.Text("tables.Fact<") + Texts.RowsOf(use.Table) + Write.Text(">(") + Number(piece.Item) + Write.Text(");\n")
        : use.Table.IsBytes ? Write.Text("tables.Bytes();\n")
        : Write.Text("tables.Input<") + Texts.RowsOf(use.Table) + Write.Text(">(") + Number((piece.In.BytesAt ?? piece.Item) < piece.Item ? piece.Item - 1 : piece.Item) + Write.Text(");\n");

    static Write OfSchedule(Ref<SchedulePiece> piece, Ref<Division> division) => piece.Part switch
    {
        // Packed, because all strings of an assembly together may only have so many characters.
        SchedulePart.Packed => Texts.Indent(piece.In.Depth + 1) + Write.Text("new global::Canopy.Parallel.PackedKernels(static () => \"") + Write.Bytes(division.Packed) + Write.Text("\"u8),\n"),
        SchedulePart.Open => Texts.Indent(piece.In.Depth + 1) + Write.Text("new global::Canopy.Parallel.Schedule") + Texts.Begin(piece.In.Depth + 1)
            + Texts.Indent(piece.In.Depth + 2) + Write.Text("Columns = \"") + Write.Bytes(division.Columns) + Write.Text("\",\n")
            + Texts.Indent(piece.In.Depth + 2) + Write.Text("Counts = ") + Number(division.Counts) + Write.Text(",\n")
            + Texts.Indent(piece.In.Depth + 2) + Write.Text("Inputs =\n") + Texts.Indent(piece.In.Depth + 2) + Write.Text("[\n"),
        SchedulePart.EndOfInputs => Texts.Indent(piece.In.Depth + 2) + Write.Text("],\n") + Texts.Indent(piece.In.Depth + 2) + Write.Text("Facts =\n") + Texts.Indent(piece.In.Depth + 2) + Write.Text("[\n"),
        SchedulePart.EndOfFacts => Texts.Indent(piece.In.Depth + 2) + Write.Text("],\n") + Texts.Indent(piece.In.Depth + 2) + Write.Text("Rules =\n") + Texts.Indent(piece.In.Depth + 2) + Write.Text("[\n"),
        SchedulePart.EndOfRules => Texts.Indent(piece.In.Depth + 2) + Write.Text("],\n") + Texts.Indent(piece.In.Depth + 2) + Write.Text("Commands =\n") + Texts.Indent(piece.In.Depth + 2) + Write.Text("[\n"),
        _ => Texts.Indent(piece.In.Depth + 2) + Write.Text("],\n")
            + (division.Texts.Count > 0 ? Texts.Indent(piece.In.Depth + 2) + Write.Text("Texts = ") + Write.Bytes(division.Texts) + Write.Text("u8.ToArray(),\n") : Write.Nothing)
            + Texts.Indent(piece.In.Depth + 1) + (piece.Section == Section.Cuda ? Write.Text("}\n") : Write.Text("},\n")),
    };

    static Write OfClass(Ref<SchedulePiece> piece) => piece.Section switch
    {
        Section.Head => Write.Text("\n") + Texts.Indent(piece.In.Depth) + Write.Text("static class ") + Write.Bytes(piece.In.Name) + Texts.Begin(piece.In.Depth)
            + Texts.Indent(piece.In.Depth + 1) + Write.Text("public static global::Canopy.Parallel.ParallelProgram Program { get; } = new(\n"),
        Section.KernelNames => piece.Step == ItemStep.Begin ? Texts.Indent(piece.In.Depth + 1) + Write.Text("Tables,\n") + Texts.Indent(piece.In.Depth + 1) + Write.Text("[") : Write.Text("],\n"),
        Section.Assumes => piece.Step == ItemStep.Begin
            ? Texts.Indent(piece.In.Depth + 1) + Write.Text(")\n") + Texts.Indent(piece.In.Depth + 1) + Write.Text("{\n") + Texts.Indent(piece.In.Depth + 2) + Write.Text("Assumes = [")
            : Write.Text("],\n") + Texts.Indent(piece.In.Depth + 1) + Write.Text("};\n\n") + Texts.Indent(piece.In.Depth + 1) + Write.Text("static void Tables(global::Canopy.Parallel.FinishedTables tables)") + Texts.Begin(piece.In.Depth + 1),

        // A rule may compare a value with itself, which only NaN makes false. And it may not need all of what a condition decides.
        _ => Texts.End(piece.In.Depth + 1) + Write.Text("\n") + Texts.Indent(piece.In.Depth + 1) + Write.Text("#pragma warning disable CS1718, CS0219\n") + Write.Bytes(piece.In.Methods) + Write.Text("\n")
            + Texts.Indent(piece.In.Depth + 1) + Write.Text("#pragma warning restore CS1718, CS0219\n") + Texts.End(piece.In.Depth),
    };
}

/// <summary>A table in one of a schedule's lists.</summary>
[Fact(Combine.Any)] public readonly partial record struct Listed(Ref<ProgramParts> In, Section Section, SchedulePart Part, int Item, Ref<PlacedTable> Table);
