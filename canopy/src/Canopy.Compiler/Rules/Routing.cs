using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Merged kernels. Steps that look at one row after another, or go over others for each, are one route. On the CPU a route is one kernel. On a
// graphics card it ends wherever rows meet different numbers of others, because threads that run together must have the same amount of work:
// totals of how many there are give each thread of the next kernel one of them, and what was computed of the row that it came from is
// computed again.

/// <summary>The steps that lead to the rows of a relation, itself included, back to what is not one.</summary>
[Fact(Combine.Union)] public readonly partial record struct RouteOf(Ref<Node> Relation, Ref<Node> Step);

/// <summary>What that is: rows that are stored, or those of a table.</summary>
[Fact(Combine.Only)] public readonly partial record struct RouteFrom(Ref<Node> Relation, Ref<Node> From);

/// <summary>The last step of its route that goes over others.</summary>
[Fact(Combine.Max)] public readonly partial record struct LastOver(Ref<Node> Relation, Ref<Node> Step);

/// <summary>That a route has a step that leaves out rows, and that it has one after the last that goes over others.</summary>
[Fact(Combine.Any)] public readonly partial record struct LeavesOut(Ref<Node> Relation);

[Fact(Combine.Any)] public readonly partial record struct LeavesOutLast(Ref<Node> Relation);

/// <summary>Something that a route ends in: the output of a rule.</summary>
[Fact(Combine.Any)] public readonly partial record struct Ending(Ref<Partition> In, int Step, Ref<Node> Output, Ref<Node> Relation);

/// <summary>A command whose kernel runs a route, from the last step on that others have not run yet.</summary>
/// <param name="Relation">Whose route it is.</param>
/// <param name="For">What it stores: the output of a rule, or the ranges of the step that comes next.</param>
[Fact(Combine.Any)] public readonly partial record struct Running(Ref<Partition> In, Time At, CommandKind Do, KernelForm Form, Label Body, Ref<Node> Relation, Ref<Node> For);

/// <summary>The rows that the kernel goes over.</summary>
[Fact(Combine.Any)] public readonly partial record struct RunsOver(Ref<Partition> In, Time At, Label Rows);

[Stage(
    Reads = [
        typeof(Partition), typeof(DividedRule), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(TypeColumn),
        typeof(TableColumn), typeof(Slot)],
    Rules = [typeof(Following)])]
public static class Routing
{
    // The numbers of the commands for one node.

    internal const int RangesOf = 0, ExpandedBy = 1, ResultOf = 8, StoredBy = 9;

    internal static bool IsRelation(NodeKind kind) => kind is >= NodeKind.Unit and <= NodeKind.Visit;

    /// <summary>Whether a relation does something with the rows of another one, one by one.</summary>
    internal static bool IsStep(NodeKind kind) => kind is NodeKind.Filter or NodeKind.Let or NodeKind.Present or NodeKind.Expand;

    static bool GoesOver(NodeKind kind) => kind is NodeKind.Expand;

    static bool Tests(NodeKind kind) => kind is NodeKind.Filter or NodeKind.Present;

    [Rule] static Facts<LastOver> Last(Table<Node> nodes) => from node in nodes.Rows from step in node.RouteOf where GoesOver(step.Kind) select new LastOver(node, step);

    [Rule] static Facts<LeavesOut> Leaving(Table<Node> nodes) => from node in nodes.Rows from step in node.RouteOf where Tests(step.Kind) select new LeavesOut(node);

    static bool IsAfter(Ref<Node> step, Ref<Node>? other) => other is not { } known || step.Number > known.Number;

    [Rule]
    static Facts<LeavesOutLast> LeavingLast(Table<Node> nodes) =>
        from node in nodes.Rows where node.LeavesOut from step in node.RouteOf where Tests(step.Kind) && IsAfter(step, node.LastOver) select new LeavesOutLast(node);

    // Where rows are.

    [Rule]
    static Facts<Frame> Tables(Table<DividedRule> rules, Table<Node> nodes) =>
        from one in rules.Rows
        join node in nodes.Rows on one.Rule equals node.Owner
        where node.Kind == NodeKind.Scan
        from table in node.Declared
        select new Frame(one.In, node, new Label(Parameter.TableRows, table.Number, 0));

    [Rule]
    static Facts<Frame> Units(Table<DividedRule> rules, Table<Node> nodes) =>
        from one in rules.Rows join node in nodes.Rows on one.Rule equals node.Owner where node.Kind == NodeKind.Unit select new Frame(one.In, node, Labels.One());

    // Kernels.

    [Rule]
    static Facts<Ending> ByRules(Table<DividedRule> rules) =>
        from one in rules.Rows where one.In.IsMerged from output in one.Rule.Root.Second from relation in one.Rule.Root.First select new Ending(one.In, one.Step, output, relation);

    /// <summary>What makes the rows of a route.</summary>
    static CommandKind EndsWith(Target target, Ref<Node> relation) =>
        target == Target.Cpu ? (relation.LeavesOut || relation.LastOver is not null ? CommandKind.Produce : CommandKind.Apply)
        : !relation.LeavesOutLast ? CommandKind.Apply
        : target == Target.Cuda ? CommandKind.Compact : CommandKind.Emplace;

    static KernelForm FormOf(CommandKind kind) => kind switch { CommandKind.Apply => KernelForm.Each, CommandKind.Produce => KernelForm.Stream, CommandKind.Compact => KernelForm.Compact, _ => KernelForm.Storing };

    /// <summary>The parameter that has the first kernel of a command.</summary>
    static Parameter KernelOf(CommandKind kind) => (Parameter)(32 * (int)kind);

    static Label BodyAt(int place) => new(Parameter.ApplyKernel, place, 0);

    [Rule]
    static Facts<Running> Ends(Table<Ending> endings) =>
        from one in endings
        let kind = EndsWith(one.In.Target, one.Relation)
        select new Running(one.In, new Time(one.Step, Times.Of(one.Output.Number, StoredBy), 0), kind, FormOf(kind), BodyAt(Times.Of(one.Output.Number, StoredBy)), one.Relation, one.Output);

    // Before rows are put next to each other, those of each are counted.
    [Rule]
    static Facts<Running> Counts(Table<Ending> endings) =>
        from one in endings
        where EndsWith(one.In.Target, one.Relation) == CommandKind.Emplace
        select new Running(
            one.In, new Time(one.Step, Times.Of(one.Output.Number, ResultOf), 0), CommandKind.Apply, KernelForm.Counting, BodyAt(Times.Of(one.Output.Number, StoredBy)), one.Relation, one.Output);

    [Rule]
    static Facts<Running> Ranges(Table<Ending> endings) =>
        from one in endings
        where one.In.Target != Target.Cpu
        from step in one.Relation.RouteOf
        where GoesOver(step.Kind)
        from input in step.First
        select new Running(
            one.In, new Time(one.Step, Times.Of(step.Number, RangesOf), 0), CommandKind.Apply, KernelForm.Stage, BodyAt(Times.Of(step.Number, RangesOf)), input, step);

    static bool IsExpanded(Ref<Running> run) => run.In.Target != Target.Cpu && run.Relation.LastOver is not null;

    [Rule]
    static Facts<RunsOver> OverFrame(Table<Running> runs, Table<Frame> frames) =>
        from run in runs.Rows
        where !IsExpanded(run)
        from first in run.Relation.RouteFrom
        join frame in frames on new { run.In, Relation = first } equals new { frame.In, frame.Relation }
        select new RunsOver(run.In, run.At, frame.Rows);

    [Rule]
    static Facts<RunsOver> OverExpanded(Table<Running> runs) =>
        from run in runs.Rows where IsExpanded(run) from step in run.Relation.LastOver select new RunsOver(run.In, run.At, new Label(Parameter.ExpandExpanded, Times.Of(step.Number, ExpandedBy), 0));

    // What they do.

    [Rule]
    static Facts<Doing> Binds(Table<Running> runs) => from run in runs.Rows from first in run.Relation.RouteFrom select new Doing(run.In, run.Body, -1, Task.Bind, first);

    static Task TaskFor(Ref<Running> run, Ref<Node> step) =>
        run.In.Target == Target.Cpu ? (GoesOver(step.Kind) ? Task.GoOver : Task.Run)
        : IsAfter(step, run.Relation.LastOver) ? Task.Run
        : !GoesOver(step.Kind) ? Task.Define
        : run.Relation.LastOver == step ? Task.Enter : Task.At;

    [Rule]
    static Facts<Doing> Steps(Table<Running> runs) => from run in runs.Rows from step in run.Relation.RouteOf select new Doing(run.In, run.Body, step.Number, TaskFor(run, step), step);

    [Rule]
    static Facts<Doing> Results(Table<Running> runs) =>
        from run in runs.Rows select new Doing(run.In, run.Body, int.MaxValue, run.Form == KernelForm.Stage ? Task.StoreRange : Task.GiveFact, run.For);

    // Commands and their arguments.

    [Rule] static Facts<Command> Commands(Table<Running> runs) => from run in runs.Rows select new Command(run.In, run.At, run.Do, run.For.Owner.Name);

    /// <summary>What a command with a kernel is given besides its rows and what it writes.</summary>
    static Handed ArgumentOf(Ref<Running> run, int number) => number switch
    {
        0 => Hand.Kernel(run.Form, run.Body),
        2 => run.Do == CommandKind.Apply ? Hand.Number(1) : Hand.ColumnsRead(),
        3 => run.Do == CommandKind.Apply ? Hand.ColumnsRead() : Hand.CountsRead(),
        4 => run.Do == CommandKind.Apply ? Hand.CountsRead() : run.Do == CommandKind.Emplace ? Hand.Column(new Label(Parameter.ApplyWrites, run.At.At - 1, 1)) : Hand.NewCount(),
        5 => run.Do == CommandKind.Emplace ? Hand.NewCount() : Hand.Nothing(),
        7 => run.Do == CommandKind.Emplace ? Hand.Flag(false) : run.Do == CommandKind.Produce ? Hand.Flag(IsSet(run)) : Hand.Nothing(),
        _ => Hand.Nothing(),
    };

    /// <summary>Whether a row that is made twice counts once, because what is made of all of them says no more.</summary>
    static bool IsSet(Ref<Running> run) => run.In.IsSolved && run.Relation.LastOver is not null && run.For.Declared is { } fact && fact.Combine != Combining.Sum;

    [Rule]
    static Facts<Argument> Given(Table<Running> runs) =>
        from run in runs.Rows
        from slot in run.In.Slots.Part(0, 8).Rows
        let value = ArgumentOf(run, slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(run.In, run.At, KernelOf(run.Do) + slot.Number, 0, 0, 0, value, null);

    /// <summary>The rows are always the argument after the kernel.</summary>
    [Rule]
    static Facts<Argument> Rows(Table<Running> runs, Table<RunsOver> rows) =>
        from run in runs.Rows
        join over in rows on new { run.In, run.At } equals new { over.In, over.At }
        select new Argument(run.In, run.At, KernelOf(run.Do) + 1, 0, 0, 0, Hand.Count(over.Rows), null);

    static Parameter WritesOf(CommandKind kind) => kind switch
    {
        CommandKind.Apply => Parameter.ApplyWrites,
        CommandKind.Produce => Parameter.ProduceWrites,
        CommandKind.Compact => Parameter.CompactWrites,
        _ => Parameter.EmplaceWrites,
    };

    [Rule]
    static Facts<Argument> FactsWritten(Table<Running> runs, Table<TableColumn> columns) =>
        from run in runs.Rows
        where run.Form is not (KernelForm.Counting or KernelForm.Stage)
        from fact in run.For.Declared
        join column in columns.Rows on fact equals column.Table
        select new Argument(run.In, run.At, WritesOf(run.Do), 0, 0, Labels.PartOf(column.Column, column.Leaf), Hand.NewColumn(column.As), null);

    // Where the rows of each begin and how many there are, or only that.
    [Rule]
    static Facts<Argument> RangesWritten(Table<Running> runs) =>
        from run in runs.Rows
        where run.Form is KernelForm.Counting or KernelForm.Stage
        from slot in run.In.Slots.Part(1, run.Form == KernelForm.Stage ? 2 : 1).Rows
        select new Argument(run.In, run.At, Parameter.ApplyWrites, 0, 0, slot.Number, Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Command> Expanding(Table<Running> runs) =>
        from run in runs.Rows where run.Form == KernelForm.Stage select new Command(run.In, new Time(run.At.Step, run.At.At + ExpandedBy, 0), CommandKind.Expand, run.For.Owner.Name);

    static Handed ArgumentOfExpand(int place, int number) => number switch
    {
        0 => Hand.Column(new Label(Parameter.ApplyWrites, place, 1)),
        1 => Hand.Column(new Label(Parameter.ApplyWrites, place, 2)),
        3 => Hand.NewCount(),
        4 or 5 => Hand.NewColumn(Stored.Narrow),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<Argument> Expanded(Table<Running> runs, Table<RunsOver> rows) =>
        from run in runs.Rows
        where run.Form == KernelForm.Stage
        join over in rows on new { run.In, run.At } equals new { over.In, over.At }
        from slot in run.In.Slots.Part(0, 6).Rows
        select new Argument(
            run.In, new Time(run.At.Step, run.At.At + ExpandedBy, 0), Parameter.ExpandStart + slot.Number, 0, 0, 0,
            slot.Number == 2 ? Hand.Count(over.Rows) : ArgumentOfExpand(run.At.At, slot.Number), null);

    // What comes out.

    [Rule]
    static Facts<MadeFacts> Made(Table<Running> runs, Table<RunsOver> rows) =>
        from run in runs.Rows
        where run.Form is not (KernelForm.Counting or KernelForm.Stage)
        join over in rows on new { run.In, run.At } equals new { over.In, over.At }
        select new MadeFacts(
            run.In, run.At.Step, run.Do == CommandKind.Apply ? over.Rows : new Label(run.Do switch { CommandKind.Produce => Parameter.ProduceMade, CommandKind.Compact => Parameter.CompactMade, _ => Parameter.EmplaceMade }, run.At.At, 0),
            new Label(WritesOf(run.Do), run.At.At, 0));
}

[Repeat(BoundedBy = "how deep rules are")]
static class Following
{
    [Rule] static Facts<RouteOf> OwnStep(Table<Node> nodes) => from node in nodes.Rows where Routing.IsStep(node.Kind) select new RouteOf(node, node);

    [Rule]
    static Facts<RouteOf> StepsBefore(Table<Node> nodes) =>
        from node in nodes.Rows where Routing.IsStep(node.Kind) from input in node.First from step in input.RouteOf select new RouteOf(node, step);

    [Rule] static Facts<RouteFrom> FromItself(Table<Node> nodes) => from node in nodes.Rows where Routing.IsRelation(node.Kind) && !Routing.IsStep(node.Kind) select new RouteFrom(node, node);

    [Rule]
    static Facts<RouteFrom> FromInput(Table<Node> nodes) =>
        from node in nodes.Rows where Routing.IsStep(node.Kind) from input in node.First from first in input.RouteFrom select new RouteFrom(node, first);
}

/// <summary>Divides the rules of plans.</summary>
[Pipeline(
    Inputs = [
        typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(Slot), typeof(Partition), typeof(DividedRule), typeof(TypeColumn),
        typeof(TableColumn), typeof(FactIn), typeof(CoveredBy), typeof(AnyOrderOf), typeof(ClimbedBy), typeof(byte)],
    Stages = [typeof(Routing), typeof(Climbing), typeof(Carrying)],
    Outputs = [typeof(Command), typeof(Argument), typeof(Doing), typeof(MadeFacts), typeof(ResultAlong), typeof(KeptAt)])]
public static partial class RuleDividing;
