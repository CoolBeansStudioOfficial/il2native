using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The class that a host uses to run a pipeline.

/// <param name="Namespace">Empty for none.</param>
/// <param name="Steps">What it does in scalar mode, in order.</param>
/// <param name="Plan">The whole pipeline in the text form of plans, packed.</param>
/// <param name="Program">What parallel back ends need.</param>
/// <param name="Solution">The same for its solution, if there is one.</param>
/// <param name="Lines">All that there are, which are the same for every pipeline.</param>
[Table] public readonly partial record struct Pipe(
    Range<byte> Namespace, Range<byte> Name, Range<TableUse> Inputs, Range<TableUse> Outputs, Range<StepOf> Steps, Range<byte> Plan, Ref<ProgramParts> Program, Ref<ProgramParts>? Solution,
    Range<PipeLine> Lines);

[Table] public readonly partial record struct TableUse(Ref<Declared> Table);

/// <summary>A rule, or a repeat with all of its rules.</summary>
/// <param name="Grows">The facts that a repeat adds to.</param>
[Table] public readonly partial record struct StepOf(bool IsRepeat, Range<RuleOf> Rules, Range<TableUse> Grows);

/// <param name="Produces">The fact it produces, or none if it writes bytes.</param>
[Table] public readonly partial record struct RuleOf(Ref<Name> Name, Ref<Declared>? Produces);

/// <summary>What is written for a pipeline, in its order.</summary>
public enum PipeLineKind
{
    Begin, Input, StartInputs, StartInput, Output, OutputTable, OutputBytes, StartOutputs, StartTable, StartBytes, Plan, Declare, Step, EndOfSteps, Program, NameProgram, Solution, Rest,
}

/// <summary>What is written for a step, in its order. Other lines have only the first.</summary>
public enum StepPart { Begin, Rule, End, Settle, SettleTable, EndOfSettle, Finish }

[Table] public readonly partial record struct PipeLine(PipeLineKind Line, StepPart Part);

/// <summary>Where a rule is among all rules of a pipeline.</summary>
[Fact(Combine.Any)] public readonly partial record struct RuleAt(Ref<Pipe> In, int Step, int Number, Ref<StepOf> Of, Ref<RuleOf> Rule);

/// <summary>The first rule that produces a fact, and the last step that does.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstMade(Ref<Pipe> In, Ref<Declared> Fact, long Place);

[Fact(Combine.Max)] public readonly partial record struct LastMade(Ref<Pipe> In, Ref<Declared> Fact, int Step);

/// <summary>That rows of a fact refer to each other, so all that a step adds to are put in their final order together.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSettled(Ref<StepOf> Step);

/// <summary>Something that is written for a pipeline with the identifier of a rule's class or of a table in it.</summary>
/// <param name="Place">The number of the step.</param>
/// <param name="Item">Which of several it is, for a part of a step.</param>
[Fact(Combine.Any)] public readonly partial record struct Identified(
    Ref<Pipe> In, PipeLineKind Line, int Place, StepPart Part, long Item, Ref<Name> Name, Ref<Declared>? Table, Ref<StepOf>? Step, Ref<RuleOf>? Rule);

/// <summary>Something that is written for a pipeline.</summary>
/// <param name="Place">The number of the step, or of what a line is for.</param>
/// <param name="Item">Which of several it is, for a part of a step.</param>
/// <param name="IsAfter">Whether it comes after the identifier.</param>
/// <param name="Break">For an identifier: the part of it.</param>
/// <param name="Schedule">For the classes of parallel back ends: a piece of one.</param>
[Fact(Combine.Any)] public readonly partial record struct PipePiece(
    Ref<Pipe> In, PipeLineKind Line, int Place, StepPart Part, long Item, Ref<Declared>? Table, bool IsAfter, Ref<StepOf>? Step, Ref<RuleOf>? Rule, Ref<Break>? Break, Ref<SchedulePiece>? Schedule);

[Fact(Combine.Sum)] public readonly partial record struct PipeCodeSize(Ref<Pipe> In, long Bytes);

[Stage(Reads =
[
    typeof(Pipe), typeof(TableUse), typeof(StepOf), typeof(RuleOf), typeof(PipeLine), typeof(Declared), typeof(Field), typeof(Name), typeof(LastDot), typeof(Break), typeof(NextBreak), typeof(SchedulePiece), typeof(WidthOfRule), typeof(StatesOfRule), typeof(ProgramParts),
    typeof(Division), typeof(PlacedTable), typeof(PlacedRule), typeof(NumberOf), typeof(CommandForm), typeof(ListOf), typeof(GivenCommand), typeof(GivenArgument), typeof(AssumedTiling), typeof(BytesAt), typeof(byte),
])]
public static class PipelineCode
{
    // The order of steps.

    [Rule]
    static Facts<RuleAt> Rules(Table<Pipe> pipes) =>
        from pipe in pipes.Rows
        from step in pipe.Steps.Rows
        from rule in step.Rules.Rows
        select new RuleAt(pipe, pipe.Steps.IndexOf(step) ?? 0, step.Rules.IndexOf(rule) ?? 0, step, rule);

    [Rule] static Facts<FirstMade> First(Table<RuleAt> rules) => from one in rules from fact in one.Rule.Produces select new FirstMade(one.In, fact, ((long)one.Step << 32) + one.Number);

    [Rule] static Facts<LastMade> Last(Table<RuleAt> rules) => from one in rules from fact in one.Rule.Produces select new LastMade(one.In, fact, one.Step);

    [Rule] static Facts<IsSettled> Settled(Table<StepOf> steps) => from step in steps.Rows from fact in step.Grows.Rows where step.IsRepeat && fact.Table.Nesting > 0 select new IsSettled(step);

    // What is written.

    static bool IsOnce(PipeLineKind line) => line is PipeLineKind.Begin or PipeLineKind.StartInputs or PipeLineKind.Output or PipeLineKind.StartOutputs or PipeLineKind.Plan or PipeLineKind.EndOfSteps or PipeLineKind.NameProgram or PipeLineKind.Rest;

    [Rule]
    static Facts<PipePiece> Once(Table<Pipe> pipes) =>
        from pipe in pipes.Rows from line in pipe.Lines.Rows where IsOnce(line.Line) select new PipePiece(pipe, line.Line, 0, StepPart.Begin, 0, null, false, null, null, null, null);

    [Rule]
    static Facts<PipePiece> Inputs(Table<Pipe> pipes) =>
        from pipe in pipes.Rows
        from line in pipe.Lines.Rows
        where line.Line is PipeLineKind.Input or PipeLineKind.StartInput
        from table in pipe.Inputs.Rows
        select new PipePiece(pipe, line.Line, pipe.Inputs.IndexOf(table) ?? 0, StepPart.Begin, 0, table.Table, false, null, null, null, null);

    [Rule]
    static Facts<PipePiece> Outputs(Table<Pipe> pipes) =>
        from pipe in pipes.Rows
        from line in pipe.Lines.Rows
        where line.Line is PipeLineKind.OutputTable or PipeLineKind.StartTable
        from table in pipe.Outputs.Rows
        select new PipePiece(pipe, line.Line, pipe.Outputs.IndexOf(table) ?? 0, StepPart.Begin, 0, table.Table, false, null, null, null, null);

    [Rule]
    static Facts<PipePiece> WrittenBytes(Table<RuleAt> rules) =>
        from one in rules
        where one.Rule.Produces is null
        from line in one.In.Lines.Rows
        where line.Line is PipeLineKind.OutputBytes or PipeLineKind.StartBytes
        select new PipePiece(one.In, line.Line, one.Step, StepPart.Begin, one.Number, null, false, null, one.Rule, null, null);

    [Rule]
    static Facts<PipePiece> Steps(Table<Pipe> pipes) =>
        from pipe in pipes.Rows
        from step in pipe.Steps.Rows
        from line in pipe.Lines.Rows
        where line.Line == PipeLineKind.Step && (line.Part is StepPart.Begin or StepPart.End || (line.Part is StepPart.Settle or StepPart.EndOfSettle && step.IsSettled))
        select new PipePiece(pipe, PipeLineKind.Step, pipe.Steps.IndexOf(step) ?? 0, line.Part, 0, null, false, step, null, null, null);

    [Rule]
    static Facts<PipePiece> Programs(Table<Pipe> pipes, Table<SchedulePiece> pieces) =>
        from pipe in pipes.Rows join piece in pieces.Rows on pipe.Program equals piece.In select new PipePiece(pipe, PipeLineKind.Program, 0, StepPart.Begin, 0, null, false, null, null, null, piece);

    [Rule]
    static Facts<PipePiece> Solutions(Table<Pipe> pipes, Table<SchedulePiece> pieces) =>
        from pipe in pipes.Rows
        from solution in pipe.Solution
        join piece in pieces.Rows on solution equals piece.In
        select new PipePiece(pipe, PipeLineKind.Solution, 0, StepPart.Begin, 0, null, false, null, null, null, piece);

    // What has an identifier.

    [Rule]
    static Facts<Identified> Declaring(Table<LastMade> facts) =>
        from fact in facts select new Identified(fact.In, PipeLineKind.Declare, 0, StepPart.Begin, 0, fact.Fact.Name, fact.Fact, null, null);

    [Rule]
    static Facts<Identified> Calling(Table<RuleAt> rules) =>
        from one in rules select new Identified(one.In, PipeLineKind.Step, one.Step, StepPart.Rule, one.Number, one.Rule.Name, null, one.Of, one.Rule);

    [Rule]
    static Facts<Identified> Settling(Table<Pipe> pipes) =>
        from pipe in pipes.Rows
        from step in pipe.Steps.Rows
        where step.IsSettled
        from fact in step.Grows.Rows
        select new Identified(pipe, PipeLineKind.Step, pipe.Steps.IndexOf(step) ?? 0, StepPart.SettleTable, step.Grows.IndexOf(fact) ?? 0, fact.Table.Name, fact.Table, null, null);

    // A fact is finished after the last step that produces it. Those of one step are in the order in which they first came.
    [Rule]
    static Facts<Identified> Finishing(Table<LastMade> facts, Table<FirstMade> firsts) =>
        from fact in facts
        join first in firsts on new { fact.In, fact.Fact } equals new { first.In, first.Fact }
        select new Identified(fact.In, PipeLineKind.Step, fact.Step, StepPart.Finish, first.Place, fact.Fact.Name, fact.Fact, null, null);

    [Rule]
    static Facts<PipePiece> BeforeIdentifiers(Table<Identified> all) =>
        from one in all select new PipePiece(one.In, one.Line, one.Place, one.Part, one.Item, one.Table, false, one.Step, one.Rule, null, null);

    [Rule]
    static Facts<PipePiece> AfterIdentifiers(Table<Identified> all) =>
        from one in all select new PipePiece(one.In, one.Line, one.Place, one.Part, one.Item, one.Table, true, one.Step, one.Rule, null, null);

    // The name of a rule ends with its method, and only what is before that names the class.
    [Rule]
    static Facts<PipePiece> Identifiers(Table<Identified> all, Table<Break> breaks) =>
        from one in all
        join part in breaks.Rows on one.Name equals part.Name
        where one.Rule is null || part.At < (one.Name.LastDot ?? 0)
        select new PipePiece(one.In, one.Line, one.Place, one.Part, one.Item, one.Table, false, one.Step, one.Rule, part, null);

    [Rule] static Facts<PipeCodeSize> Sizes(Table<PipePiece> pieces) => from piece in pieces.Rows select new PipeCodeSize(piece.In, Code(piece).Size);

    [Rule] static Bytes Pipelines(Table<PipePiece> pieces) => (from piece in pieces.Rows orderby piece select piece).WriteBytes(piece => Code(piece));

    static Write Code(Ref<PipePiece> piece) =>
        piece.Schedule is { } schedule ? ScheduleCode.Code(schedule)
        : piece.Break is { } part ? Naming.InIdentifier(part)
        : piece.Line switch
        {
            PipeLineKind.Declare => piece.IsAfter ? Write.Text(".Declare(run);\n") : Texts.Indent(Inside(piece.In) + 1) + Write.Text("global::Canopy.Generated."),
            PipeLineKind.Step => OfStep(piece),
            PipeLineKind.OutputBytes or PipeLineKind.StartBytes => piece.Rule is { } rule ? OfBytes(piece.In, rule, piece.Line) : Write.Nothing,
            _ => piece.Table is { } table ? OfTable(piece.In, table, piece.Line) : OfPipe(piece.In, piece.Line),
        };

    /// <summary>How deep everything is that is in the class.</summary>
    static int Inside(Ref<Pipe> pipe) => pipe.Namespace.Count > 0 ? 2 : 1;

    static Write OfPipe(Ref<Pipe> pipe, PipeLineKind line) => line switch
    {
        PipeLineKind.Begin => Write.Text("// <auto-generated/>\n#nullable enable\n#pragma warning disable CS1591\n")
            + (pipe.Namespace.Count > 0 ? Write.Text("namespace ") + Write.Bytes(pipe.Namespace) + Write.Text("\n{\n") : Write.Nothing)
            + Texts.Indent(Inside(pipe) - 1) + Write.Text("static partial class ") + Write.Bytes(pipe.Name) + Texts.Begin(Inside(pipe) - 1)
            + Texts.Indent(Inside(pipe)) + Write.Text("/// <summary>The tables this pipeline is given.</summary>\n")
            + Texts.Indent(Inside(pipe)) + Write.Text("public sealed class Input : global::Canopy.Input") + Texts.Begin(Inside(pipe)),
        PipeLineKind.StartInputs => Write.Text("\n") + Texts.Indent(Inside(pipe) + 1) + Write.Text("public Input()") + Texts.Begin(Inside(pipe) + 1),
        PipeLineKind.Output => Texts.End(Inside(pipe) + 1) + Texts.End(Inside(pipe)) + Write.Text("\n")
            + Texts.Indent(Inside(pipe)) + Write.Text("/// <summary>What this pipeline produces.</summary>\n")
            + Texts.Indent(Inside(pipe)) + Write.Text("public sealed class Output") + Texts.Begin(Inside(pipe)),
        PipeLineKind.StartOutputs => Write.Text("\n") + Texts.Indent(Inside(pipe) + 1) + Write.Text("internal Output(global::Canopy.Scalar.Results results)") + Texts.Begin(Inside(pipe) + 1),
        PipeLineKind.Plan => Plan(pipe),
        PipeLineKind.EndOfSteps => Texts.End(Inside(pipe)),
        PipeLineKind.NameProgram => Write.Text("\n") + Texts.Indent(Inside(pipe)) + Write.Text("static global::System.Func<global::Canopy.Parallel.ParallelProgram> Program { get; } = static () => ParallelParts.Program;\n"),
        _ => Write.Text("\n") + Texts.Indent(Inside(pipe)) + (pipe.Solution is not null
                ? Write.Text("static global::System.Func<global::Canopy.Parallel.ParallelProgram>? Solution { get; } = static () => SolvedParts.Program;\n")
                : Write.Text("static global::System.Func<global::Canopy.Parallel.ParallelProgram>? Solution => null;\n"))
            + Texts.End(Inside(pipe) - 1) + (pipe.Namespace.Count > 0 ? Write.Text("}\n") : Write.Nothing),
    };

    /// <summary>What comes between the outputs and the steps.</summary>
    static Write Plan(Ref<Pipe> pipe) =>
        Texts.End(Inside(pipe) + 1) + Texts.End(Inside(pipe)) + Write.Text("\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("/// <summary>The whole pipeline as the back ends see it.</summary>\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("public static string Plan => global::Canopy.Parallel.PackedText.Unpack(\"") + Write.Bytes(pipe.Plan) + Write.Text("\"u8);\n\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("/// <summary>Runs the pipeline on one device, from start to finish.</summary>\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("public static global::Canopy.RunResult<Output> Run(Input input, global::Canopy.Device device, global::Canopy.RunOptions? options = null)") + Texts.Begin(Inside(pipe))
        + Texts.Indent(Inside(pipe) + 1) + Write.Text("return global::Canopy.Parallel.PipelineRun.Execute(input, device, options, Schedule, Program, Solution, static results => new Output(results));\n")
        + Texts.End(Inside(pipe)) + Write.Text("\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("/// <summary>The same without blocking, which is how a graphics card in a browser is run.</summary>\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("public static global::System.Threading.Tasks.ValueTask<global::Canopy.RunResult<Output>> RunAsync(Input input, global::Canopy.Device device, global::Canopy.RunOptions? options = null)") + Texts.Begin(Inside(pipe))
        + Texts.Indent(Inside(pipe) + 1) + Write.Text("return global::Canopy.Parallel.PipelineRun.ExecuteAsync(input, device, options, Schedule, Program, Solution, static results => new Output(results));\n")
        + Texts.End(Inside(pipe)) + Write.Text("\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("/// <summary>What a run would take on a device. With earlier results of this pipeline it is much more exact.</summary>\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("public static global::Canopy.Estimate Estimate(Input input, global::Canopy.Device device, global::System.Collections.Generic.IEnumerable<global::Canopy.RunResult<Output>>? past = null, global::Canopy.RunOptions? options = null)")
        + Texts.Begin(Inside(pipe))
        + Texts.Indent(Inside(pipe) + 1) + Write.Text("return global::Canopy.Parallel.PipelineRun.Estimate(input, device, options, Program, Solution, past);\n")
        + Texts.End(Inside(pipe)) + Write.Text("\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("/// <summary>Those of some devices that can run it, the one expected to be fastest first. The host picks, which usually is the first.</summary>\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("public static global::System.Collections.Generic.IReadOnlyList<(global::Canopy.Device Device, global::Canopy.Estimate Estimate)> Estimates(Input input, global::System.Collections.Generic.IEnumerable<global::Canopy.Device> devices, global::System.Collections.Generic.IEnumerable<global::Canopy.RunResult<Output>>? past = null, global::Canopy.RunOptions? options = null)")
        + Texts.Begin(Inside(pipe))
        + Texts.Indent(Inside(pipe) + 1) + Write.Text("return global::Canopy.Parallel.PipelineRun.Rank(input, devices, options, Program, Solution, past);\n")
        + Texts.End(Inside(pipe)) + Write.Text("\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("/// <summary>Prepares a device's kernels without running, and says how long that took. A run on another device may go on meanwhile.</summary>\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("public static global::System.TimeSpan Prepare(global::Canopy.Device device, global::Canopy.RunOptions? options = null)") + Texts.Begin(Inside(pipe))
        + Texts.Indent(Inside(pipe) + 1) + Write.Text("return global::Canopy.Parallel.PipelineRun.Prepare(device, options, Program, Solution);\n")
        + Texts.End(Inside(pipe)) + Write.Text("\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("/// <summary>The same without blocking, which is how a graphics card in a browser is prepared.</summary>\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("public static global::System.Threading.Tasks.ValueTask<global::System.TimeSpan> PrepareAsync(global::Canopy.Device device, global::Canopy.RunOptions? options = null)") + Texts.Begin(Inside(pipe))
        + Texts.Indent(Inside(pipe) + 1) + Write.Text("return global::Canopy.Parallel.PipelineRun.PrepareAsync(device, options, Program, Solution);\n")
        + Texts.End(Inside(pipe)) + Write.Text("\n")
        + Texts.Indent(Inside(pipe)) + Write.Text("static void Schedule(global::Canopy.Scalar.ScalarRun run)") + Texts.Begin(Inside(pipe));

    static Write OfTable(Ref<Pipe> pipe, Ref<Declared> table, PipeLineKind line) => line switch
    {
        PipeLineKind.Input => Texts.Indent(Inside(pipe) + 1)
            + (table.IsBytes ? Write.Text("/// <summary>The bytes that ranges of the input refer to.</summary>\n")
                : Write.Text("/// <summary>The rows of this table that the pipeline is given. <inheritdoc cref=\"") + Texts.RowsOf(table) + Write.Text("\" path=\"/summary/node()\"/></summary>\n"))
            + Texts.Indent(Inside(pipe) + 1) + Write.Text("public global::Canopy.TableBuilder<") + Texts.RowsOf(table) + Write.Text("> ") + InputName(table) + Write.Text(" { get; }\n"),
        PipeLineKind.StartInput => Texts.Indent(Inside(pipe) + 2) + InputName(table)
            + (table.IsBytes ? Write.Text(" = CreateBytes();\n") : Write.Text(" = Create<") + Texts.RowsOf(table) + Write.Text(">();\n")),
        PipeLineKind.OutputTable => Texts.Indent(Inside(pipe) + 1) + Write.Text("/// <summary>What the pipeline found of this fact. <inheritdoc cref=\"") + Texts.RowsOf(table) + Write.Text("\" path=\"/summary/node()\"/></summary>\n")
            + Texts.Indent(Inside(pipe) + 1) + Write.Text("public global::Canopy.ResultTable<") + Texts.RowsOf(table) + Write.Text("> ") + Naming.LastOf(table.Name) + Write.Text(" { get; }\n"),
        _ => Texts.Indent(Inside(pipe) + 2) + Naming.LastOf(table.Name) + Write.Text(" = results.Result<") + Texts.RowsOf(table) + Write.Text(">();\n"),
    };

    static Write InputName(Ref<Declared> table) => table.IsBytes ? Write.Text("Bytes") : Naming.LastOf(table.Name);

    static Write OfBytes(Ref<Pipe> pipe, Ref<RuleOf> rule, PipeLineKind line) =>
        line == PipeLineKind.OutputBytes
            ? Texts.Indent(Inside(pipe) + 1) + Write.Text("public global::System.ReadOnlyMemory<byte> ") + Naming.LastOf(rule.Name) + Write.Text(" { get; }\n")
            : Texts.Indent(Inside(pipe) + 2) + Naming.LastOf(rule.Name) + Write.Text(" = results.Written(\"") + Write.Bytes(rule.Name.Text) + Write.Text("\");\n");

    static Write OfStep(Ref<PipePiece> piece) => piece.Part switch
    {
        StepPart.Begin => Texts.Indent(Inside(piece.In) + 1) + (piece.Step is { } step && step.IsRepeat ? Write.Text("run.Repeat(") : Write.Text("run.Rule(")),
        StepPart.Rule => piece.Rule is { } rule && piece.Step is { } step ? OfCall(rule, step.IsRepeat, piece.Item > 0, piece.IsAfter) : Write.Nothing,
        StepPart.Settle => Texts.Indent(Inside(piece.In) + 1) + Write.Text("run.Settle("),
        StepPart.SettleTable => piece.IsAfter ? Write.Text(".Rows(run)") : piece.Item > 0 ? Write.Text(", global::Canopy.Generated.") : Write.Text("global::Canopy.Generated."),
        StepPart.Finish => piece.IsAfter ? Write.Text(".Finish(run);\n") : Texts.Indent(Inside(piece.In) + 1) + Write.Text("global::Canopy.Generated."),
        _ => Write.Text(");\n"),
    };

    /// <summary>A rule by its name and its method. Those of a repeat are pairs of these.</summary>
    static Write OfCall(Ref<RuleOf> rule, bool isRepeat, bool isNext, bool isAfter) =>
        isAfter ? Write.Text(".") + Naming.LastOf(rule.Name) + (isRepeat ? Write.Text(")") : Write.Nothing)
        : (isNext ? Write.Text(", ") : Write.Nothing) + (isRepeat ? Write.Text("(\"") : Write.Text("\"")) + Write.Bytes(rule.Name.Text) + Write.Text("\", global::Canopy.Generated.");
}

/// <summary>Writes the classes for the rules and the pipelines of a project.</summary>
[Pipeline(
    Inputs =
    [
        typeof(RuleClass), typeof(ClassRule), typeof(RowType), typeof(ClassLine), typeof(Pipe), typeof(TableUse), typeof(StepOf), typeof(RuleOf), typeof(PipeLine),
        typeof(ProgramParts), typeof(Division), typeof(PlacedTable), typeof(PlacedRule), typeof(NumberOf), typeof(CommandForm), typeof(ListOf), typeof(GivenCommand), typeof(GivenArgument), typeof(AssumedTiling), typeof(PartOf),
        typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(byte),
    ],
    Stages = [typeof(Naming), typeof(RuleCode), typeof(ScheduleCode), typeof(PipelineCode)],
    Outputs = [typeof(RuleCodeSize), typeof(PipeCodeSize)])]
public static partial class ProgramWriting;
