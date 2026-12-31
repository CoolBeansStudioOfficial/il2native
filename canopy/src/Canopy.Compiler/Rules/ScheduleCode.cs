using Canopy.Parallel;

namespace Canopy.Compiler.Rules;

// The classes that have what parallel back ends need to run a pipeline: its schedule for each of them, and their kernels.

/// <param name="Name">What the class is called.</param>
/// <param name="Depth">How deep it is in others.</param>
/// <param name="Kernels">A number for each kernel of the CPU. One below zero is a kernel of the unsolved form: -1 the first, -2 the second.</param>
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
    Range<byte> Packed, Range<byte> Columns, int Counts, Range<PlacedTable> Inputs, Range<PlacedTable> Facts, Range<PlacedRule> Rules, Range<GivenCommand> Commands, Range<GivenArgument> Arguments, Range<byte> Texts);

/// <param name="Rows">Its row count.</param>
/// <param name="UnknownRows">For sets with a limit, how many are unknown.</param>
[Table] public readonly partial record struct PlacedTable(Ref<Declared> Table, bool IsOutput, int Rows, Range<NumberOf> Columns, int UnknownRows, Range<NumberOf> Unknown);

/// <param name="Bytes">The column of the bytes that it writes, or -1.</param>
/// <param name="Rounds">The row count that says how many rounds it took.</param>
/// <param name="Fact">The fact that it makes, or null for bytes.</param>
/// <param name="States">The numbers of values of each state that it is solved for.</param>
/// <param name="Operation">What it became part of, or nothing.</param>
[Table] public readonly partial record struct PlacedRule(Ref<Name> Name, int Rows, int Bytes, int Rounds, Ref<Declared>? Fact, Range<NumberOf> States, Range<byte> Operation);

/// <summary>How many bytes a row of a fact has.</summary>
[Fact(Combine.Sum)] public readonly partial record struct WidthOfFact(Ref<Division> Division, Ref<Declared> Fact, int Bytes);

[Fact(Combine.Only)] public readonly partial record struct WidthOfRule(Ref<PlacedRule> Rule, int Bytes);

/// <summary>How many values its first states have together.</summary>
[Fact(Combine.Any)] public readonly partial record struct StatesTogether(Ref<PlacedRule> Rule, int First, int Number);

/// <summary>The same for all of them.</summary>
[Fact(Combine.Only)] public readonly partial record struct StatesOfRule(Ref<PlacedRule> Rule, int Number);

[Table] public readonly partial record struct NumberOf(int Value);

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
/// <param name="Item">Which of several it is for. For commands, the step of the plan.</param>
/// <param name="Turn">For commands: when they come in that step.</param>
/// <param name="As">For commands: the argument that it is a part of.</param>
/// <param name="Number">Which of several numbers of an item it is, or for an argument its place in that.</param>
[Fact(Combine.Any)] public readonly partial record struct SchedulePiece(
    Ref<ProgramParts> In, Section Section, SchedulePart Part, int Item, long Turn, Parameter As, ItemStep Step, long Number, Ref<PlacedTable>? Table, Ref<NumberOf>? Value, Ref<PlacedRule>? Rule,
    Ref<GivenCommand>? Command, Ref<GivenArgument>? Argument, Ref<TableUse>? Use, Ref<AssumedTiling>? Tiling);

/// <summary>A back end's schedule in a class.</summary>
[Fact(Combine.Any)] public readonly partial record struct DivisionOf(Ref<ProgramParts> In, Section Section, Ref<Division> Division);

[Stage(Reads =
[
    typeof(ProgramParts), typeof(Division), typeof(PlacedTable), typeof(PlacedRule), typeof(NumberOf), typeof(CommandForm), typeof(ListOf), typeof(GivenCommand), typeof(GivenArgument), typeof(AssumedTiling), typeof(PartOf), typeof(TableUse), typeof(Declared), typeof(Name), typeof(byte),
], Rules = [typeof(Multiplying)])]
public static class ScheduleCode
{
    // What is said of each rule.

    [Rule]
    static Facts<WidthOfFact> Widths(Table<Division> divisions) =>
        from division in divisions.Rows
        from table in division.Facts.Rows
        from column in table.Columns.Rows
        select new WidthOfFact(division, table.Table, division.Columns.At(column.Value) is { } kind && kind.Value == (byte)'w' ? 8 : 4);

    // All back ends state what the CPU has.
    [Rule]
    static Facts<WidthOfRule> OfRules(Table<DivisionOf> divisions, Table<WidthOfFact> widths) =>
        from one in divisions
        from rule in one.Division.Rules.Rows
        from fact in rule.Fact
        join width in widths on new { Division = one.In.Cpu, Fact = fact } equals new { width.Division, width.Fact }
        select new WidthOfRule(rule, width.Bytes);

    [Rule] static Facts<StatesOfRule> AllStates(Table<StatesTogether> all) => from one in all where one.First == one.Rule.States.Count select new StatesOfRule(one.Rule, one.Number);

    [Rule] static Facts<DivisionOf> Cpu(Table<ProgramParts> programs) => from one in programs.Rows select new DivisionOf(one, Section.Cpu, one.Cpu);

    [Rule] static Facts<DivisionOf> WebGpu(Table<ProgramParts> programs) => from one in programs.Rows select new DivisionOf(one, Section.WebGpu, one.WebGpu);

    [Rule] static Facts<DivisionOf> Cuda(Table<ProgramParts> programs) => from one in programs.Rows select new DivisionOf(one, Section.Cuda, one.Cuda);

    [Rule]
    static Facts<BytesAt> Bytes(Table<ProgramParts> programs) => from one in programs.Rows from use in one.Inputs.Rows where use.Table.IsBytes select new BytesAt(one, one.Inputs.IndexOf(use) ?? 0);

    // What there is once.

    [Rule] static Facts<SchedulePiece> Head(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.Head, SchedulePart.Packed, 0, 0, None, ItemStep.Begin, 0, null, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> BeforeKernels(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.KernelNames, SchedulePart.Packed, -1, 0, None, ItemStep.Begin, 0, null, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> AfterKernels(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.KernelNames, SchedulePart.Packed, one.Kernels.Count, 0, None, ItemStep.End, 0, null, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> BeforeAssumed(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.Assumes, SchedulePart.Packed, -1, 0, None, ItemStep.Begin, 0, null, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> AfterAssumed(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.Assumes, SchedulePart.Packed, one.Assumes.Count, 0, None, ItemStep.End, 0, null, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> Methods(Table<ProgramParts> programs) => from one in programs.Rows select new SchedulePiece(one, Section.Methods, SchedulePart.Packed, 0, 0, None, ItemStep.Begin, 0, null, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> OfSchedules(Table<DivisionOf> divisions) =>
        from one in divisions
        from part in one.In.Parts.Rows
        where part.Part is SchedulePart.Open or SchedulePart.EndOfInputs or SchedulePart.EndOfFacts or SchedulePart.EndOfRules or SchedulePart.End || (part.Part == SchedulePart.Packed && one.Section != Section.Cpu)
        select new SchedulePiece(one.In, one.Section, part.Part, 0, 0, None, ItemStep.Begin, 0, null, null, null, null, null, null, null);

    // What there are several of.

    [Rule]
    static Facts<SchedulePiece> KernelNames(Table<ProgramParts> programs) =>
        from one in programs.Rows from kernel in one.Kernels.Rows select new SchedulePiece(one, Section.KernelNames, SchedulePart.Packed, one.Kernels.IndexOf(kernel) ?? 0, 0, None, ItemStep.Numbers, 0, null, kernel, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> Tilings(Table<ProgramParts> programs) =>
        from one in programs.Rows from tiling in one.Assumes.Rows select new SchedulePiece(one, Section.Assumes, SchedulePart.Packed, one.Assumes.IndexOf(tiling) ?? 0, 0, None, ItemStep.Numbers, 0, null, null, null, null, null, null, tiling);

    [Rule]
    static Facts<SchedulePiece> InputTables(Table<ProgramParts> programs) =>
        from one in programs.Rows from use in one.Inputs.Rows select new SchedulePiece(one, Section.Tables, SchedulePart.Packed, one.Inputs.IndexOf(use) ?? 0, 0, None, ItemStep.Begin, 0, null, null, null, null, null, use, null);

    [Rule]
    static Facts<SchedulePiece> FactTables(Table<ProgramParts> programs) =>
        from one in programs.Rows from use in one.Facts.Rows select new SchedulePiece(one, Section.FactTables, SchedulePart.Packed, one.Facts.IndexOf(use) ?? 0, 0, None, ItemStep.Begin, 0, null, null, null, null, null, use, null);

    [Rule]
    static Facts<SchedulePiece> Rules(Table<DivisionOf> divisions) =>
        from one in divisions from rule in one.Division.Rules.Rows select new SchedulePiece(one.In, one.Section, SchedulePart.Rules, one.Division.Rules.IndexOf(rule) ?? 0, 0, None, ItemStep.Begin, 0, null, null, rule, null, null, null, null);

    // A command is its name, its arguments, and what ends it. Those that are in a loop come before the end of that.

    /// <summary>What comes before and after every argument.</summary>
    const Parameter None = 0, Last = (Parameter)int.MaxValue;

    [Rule]
    static Facts<SchedulePiece> BeforeCommands(Table<DivisionOf> divisions) =>
        from one in divisions
        from command in one.Division.Commands.Rows
        select new SchedulePiece(one.In, one.Section, SchedulePart.Commands, command.At.Step, Times.Turn(command.At), None, ItemStep.Begin, 0, null, null, null, command, null, null, null);

    [Rule]
    static Facts<SchedulePiece> AfterCommands(Table<DivisionOf> divisions) =>
        from one in divisions
        from command in one.Division.Commands.Rows
        select new SchedulePiece(
            one.In, one.Section, SchedulePart.Commands, command.At.Step, command.Do.Kind == CommandKind.Loop ? Times.EndOfLoop(command.At) : Times.Turn(command.At), Last, ItemStep.End, 0, null, null, null,
            command, null, null, null);

    [Rule]
    static Facts<SchedulePiece> BeforeLists(Table<DivisionOf> divisions) =>
        from one in divisions
        from command in one.Division.Commands.Rows
        from list in command.Do.Lists.Rows
        select new SchedulePiece(one.In, one.Section, SchedulePart.Commands, command.At.Step, Times.Turn(command.At), list.As, ItemStep.Begin, 0, null, null, null, command, null, null, null);

    [Rule]
    static Facts<SchedulePiece> AfterLists(Table<DivisionOf> divisions) =>
        from one in divisions
        from command in one.Division.Commands.Rows
        from list in command.Do.Lists.Rows
        select new SchedulePiece(one.In, one.Section, SchedulePart.Commands, command.At.Step, Times.Turn(command.At), list.As, ItemStep.End, 0, null, null, null, command, null, null, null);

    /// <summary>After everything that is in the same list or record.</summary>
    const int AfterAll = int.MaxValue, AfterFields = 255;

    static long PlaceOf(int item, int field, int place) => ((long)item << 40) + ((long)field << 32) + place;

    [Rule]
    static Facts<SchedulePiece> Arguments(Table<DivisionOf> divisions) =>
        from one in divisions
        from argument in one.Division.Arguments.Rows
        select new SchedulePiece(
            one.In, one.Section, SchedulePart.Commands, argument.At.Step, Times.Turn(argument.At), argument.As, ItemStep.Numbers, PlaceOf(argument.Item, argument.Field, argument.Place), null, null, null, null, argument,
            null, null);

    [Rule]
    static Facts<SchedulePiece> EndsOfItems(Table<DivisionOf> divisions) =>
        from one in divisions
        from argument in one.Division.Arguments.Rows
        where argument.Is is ArgumentKind.List or ArgumentKind.Record or ArgumentKind.LastList
        select new SchedulePiece(
            one.In, one.Section, SchedulePart.Commands, argument.At.Step, Times.Turn(argument.At), argument.As, ItemStep.Numbers,
            PlaceOf(argument.Item, argument.Is == ArgumentKind.Record ? AfterFields : argument.Field, AfterAll), null, null, null, null, argument, null, null);

    // A table is a name, its columns, and those of its unknown sets.

    [Rule]
    static Facts<Listed> PlacedInputs(Table<DivisionOf> divisions) =>
        from one in divisions from table in one.Division.Inputs.Rows select new Listed(one.In, one.Section, SchedulePart.Inputs, one.Division.Inputs.IndexOf(table) ?? 0, table);

    [Rule]
    static Facts<Listed> PlacedFacts(Table<DivisionOf> divisions) =>
        from one in divisions from table in one.Division.Facts.Rows select new Listed(one.In, one.Section, SchedulePart.Facts, one.Division.Facts.IndexOf(table) ?? 0, table);

    [Rule] static Facts<SchedulePiece> BeforeColumns(Table<Listed> tables) => from one in tables select new SchedulePiece(one.In, one.Section, one.Part, one.Item, 0, None, ItemStep.Begin, 0, one.Table, null, null, null, null, null, null);

    [Rule] static Facts<SchedulePiece> BetweenColumns(Table<Listed> tables) => from one in tables select new SchedulePiece(one.In, one.Section, one.Part, one.Item, 0, None, ItemStep.Middle, 0, one.Table, null, null, null, null, null, null);

    [Rule] static Facts<SchedulePiece> AfterColumns(Table<Listed> tables) => from one in tables select new SchedulePiece(one.In, one.Section, one.Part, one.Item, 0, None, ItemStep.End, 0, one.Table, null, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> Columns(Table<Listed> tables) =>
        from one in tables from number in one.Table.Columns.Rows select new SchedulePiece(one.In, one.Section, one.Part, one.Item, 0, None, ItemStep.Numbers, one.Table.Columns.IndexOf(number) ?? 0, one.Table, number, null, null, null, null, null);

    [Rule]
    static Facts<SchedulePiece> UnknownColumns(Table<Listed> tables) =>
        from one in tables from number in one.Table.Unknown.Rows select new SchedulePiece(one.In, one.Section, one.Part, one.Item, 0, None, ItemStep.MoreNumbers, one.Table.Unknown.IndexOf(number) ?? 0, one.Table, number, null, null, null, null, null);

    // As C#.

    static Write Number(int number) => number == int.MinValue ? Write.Text("int.MinValue") : number < 0 ? Write.Text("-") + Texts.Decimal(-number) : Texts.Decimal(number);

    internal static Write Code(Ref<SchedulePiece> piece) =>
        piece.Table is { } table ? OfTable(piece, table)
        : piece.Rule is { } rule ? Texts.Indent(piece.In.Depth + 2) + Write.Text("new(\"") + Write.Bytes(rule.Name.Text) + Write.Text("\", ") + Number(rule.Rows) + Write.Text(", ") + Number(rule.Bytes) + Write.Text(", ") + Number(rule.Rounds)
            + Write.Text(", ") + Number(rule.WidthOfRule ?? 1) + Write.Text(", ") + Number(rule.StatesOfRule ?? 1) + Write.Text(", \"") + Write.Bytes(rule.Operation) + Write.Text("\"),\n")
        : piece.Argument is { } argument ? OfArgument(argument, piece.Number)
        : piece.Command is { } command ? OfCommand(piece, command)
        : piece.Use is { } use ? Texts.Indent(piece.In.Depth + 2) + OfUse(piece, use)
        : piece.Tiling is { } tiling ? (piece.Item > 0 ? Write.Text(", new(") : Write.Text("new(")) + Number(tiling.Owner) + Write.Text(", ") + Number(tiling.Column) + Write.Text(", ") + Number(tiling.Table) + Write.Text(")")
        : piece.Value is { } kernel ? (piece.Item > 0 ? Write.Text(", ") : Write.Text("")) + (kernel.Value < 0 ? Write.Text("ParallelParts.K") + Number(-1 - kernel.Value) : Write.Text("K") + Number(kernel.Value))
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

    static Write IndentOf(Ref<SchedulePiece> piece, Ref<GivenCommand> command) => Texts.Indent(piece.In.Depth + (command.At.Inside > 0 ? 3 : 2));

    static Write OfCommand(Ref<SchedulePiece> piece, Ref<GivenCommand> command) =>
        piece.As == None ? IndentOf(piece, command) + Write.Text("new global::Canopy.Parallel.") + Write.Bytes(command.Do.Name) + Write.Text("(")
        : piece.As != Last ? (piece.Step == ItemStep.End ? Write.Text("]") : IsFirst(piece.As) ? Write.Text("[") : Write.Text(", ["))
        : (command.Do.Kind == CommandKind.Loop ? IndentOf(piece, command) + Write.Text("])") : Write.Text(")"))
            + (command.Rule < 0 ? Write.Nothing : Write.Text(" { Rule = ") + Number(command.Rule) + Write.Text(" }")) + Write.Text(",\n");

    static bool IsFirst(Parameter parameter) => (int)parameter % 32 == 0;

    /// <summary>Whether something comes before an argument that a comma parts it from.</summary>
    static bool IsNext(Ref<GivenArgument> argument) =>
        argument.Place > 0 ? argument.Place > 1
        : argument.Field > 0 ? argument.Field > 1
        : argument.Is is ArgumentKind.List or ArgumentKind.Record ? argument.Item > 0
        : !IsFirst(argument.As);

    static Write OfArgument(Ref<GivenArgument> argument, long place) =>
        argument.As == Parameter.ProduceFolds && argument.Number == 0 || argument.As == Parameter.LookupBeside && argument.Number < 0 ? Write.Nothing
        : (int)place == AfterAll ? (argument.Is == ArgumentKind.Record ? Write.Text(")") : Write.Text("]")) : (IsNext(argument) ? Write.Text(", ") : Write.Nothing) + (argument.As == Parameter.ProduceFolds ? Write.Text("Folds: ") : argument.As == Parameter.LookupBeside ? Write.Text("Beside: ") : Write.Nothing) + ValueOf(argument);

    static Write ValueOf(Ref<GivenArgument> argument) => argument.Is switch
    {
        ArgumentKind.Number => Number((int)argument.Number),
        ArgumentKind.Long or ArgumentKind.Text => Write.Bytes(argument.Text),
        ArgumentKind.True => Write.Text("true"),
        ArgumentKind.False => Write.Text("false"),
        ArgumentKind.Null => Write.Text("null"),
        ArgumentKind.Combine => Write.Text("global::Canopy.Parallel.GrownCombine.") + ((GrownCombine)argument.Number switch
        {
            GrownCombine.None => Write.Text("None"),
            GrownCombine.Smallest => Write.Text("Smallest"),
            GrownCombine.Largest => Write.Text("Largest"),
            GrownCombine.Only => Write.Text("Only"),
            _ => Write.Text("Union"),
        }),
        ArgumentKind.Rounds => Write.Text("global::Canopy.Parallel.Rounds.") + ((Rounds)argument.Number switch
        {
            Rounds.Waits => Write.Text("Waits"),
            Rounds.Doublings => Write.Text("Doublings"),
            _ => Write.Text("DoublingsInInput"),
        }) + Write.Text(", [\n"),
        ArgumentKind.Record => Write.Text("new("),
        _ => Write.Text("["),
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
            ? Texts.Indent(piece.In.Depth + 1) + Write.Text(")\n") + Texts.Indent(piece.In.Depth + 1) + Write.Text("{\n") + Texts.Indent(piece.In.Depth + 2) + Write.Text("KeyTables = true,\n") + Texts.Indent(piece.In.Depth + 2) + Write.Text("Assumes = [")
            : Write.Text("],\n") + Texts.Indent(piece.In.Depth + 1) + Write.Text("};\n\n") + Texts.Indent(piece.In.Depth + 1) + Write.Text("static void Tables(global::Canopy.Parallel.FinishedTables tables)") + Texts.Begin(piece.In.Depth + 1),

        // A rule may compare a value with itself, which only NaN makes false. And it may not need all of what a condition decides.
        _ => Texts.End(piece.In.Depth + 1) + Write.Text("\n") + Texts.Indent(piece.In.Depth + 1) + Write.Text("#pragma warning disable CS0162, CS0429, CS1718, CS0219\n") + Write.Bytes(piece.In.Methods) + Write.Text("\n")
            + Texts.Indent(piece.In.Depth + 1) + Write.Text("#pragma warning restore CS0162, CS0429, CS1718, CS0219\n") + Texts.End(piece.In.Depth),
    };
}

/// <summary>A table in one of a schedule's lists.</summary>
[Fact(Combine.Any)] public readonly partial record struct Listed(Ref<ProgramParts> In, Section Section, SchedulePart Part, int Item, Ref<PlacedTable> Table);

[Repeat(BoundedBy = "how many states a rule is solved for")]
static class Multiplying
{
    [Rule] static Facts<StatesTogether> None(Table<PlacedRule> rules) => from rule in rules.Rows select new StatesTogether(rule, 0, 1);

    /// <summary>More states than a rule is solved for.</summary>
    const int MostTogether = 1 << 30;

    [Rule]
    static Facts<StatesTogether> Next(Table<StatesTogether> all) =>
        from one in all
        from state in one.Rule.States.At(one.First)
        let number = one.Number * state.Value
        where number >= 0 && number <= MostTogether
        select new StatesTogether(one.Rule, one.First + 1, number);
}
