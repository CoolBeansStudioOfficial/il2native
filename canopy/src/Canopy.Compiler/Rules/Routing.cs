using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Merged kernels. Steps that look at one row after another, or go over others for each, are one route. On the CPU a route is one kernel. On a
// graphics card it ends wherever rows meet different numbers of others, because threads that run together must have the same amount of work:
// totals of how many there are give each thread of the next kernel one of them, and what was computed of the row that it came from is
// computed again.

/// <summary>What a kernel stores.</summary>
public enum Purpose
{
    /// <summary>The columns of the fact that an output emits.</summary>
    Fact,

    /// <summary>The variables of a relation that are needed after it.</summary>
    Variables,

    /// <summary>Where the rows begin that a step gives each row, and how many there are.</summary>
    Ranges,

    /// <summary>The words of the keys by which a step looks for rows, and the bucket that they are put in.</summary>
    Keys,

    /// <summary>For a growing fact: the words of its candidates, and in the end its facts in the order of the rows that they are about.</summary>
    FactWords, InOrder,

    /// <summary>For a nested one: how deep its candidates are, which of its facts are as deep as those that get their places now, what place each of these gets, and a column with the final places of the rows that it refers to.</summary>
    Depth, IsAtDepth, NextPlace, FinalPlace, IsLeft,

    /// <summary>The rows that a step gives each row, where they are found one after another: the row that they are for, and theirs.</summary>
    Members,

    /// <summary>The row that an expression refers to.</summary>
    Reference,

    /// <summary>The words of the keys by which a step looks for rows that still come.</summary>
    KeysInRounds,

    /// <summary>Nothing of its own. It changes the places that a fact, or a group, has for each row that it could be about.</summary>
    Places,

    /// <summary>The value of an expression.</summary>
    Value,

    /// <summary>The words that order something, one for each column.</summary>
    Words,

    /// <summary>What is added up for a total.</summary>
    Amount,

    /// <summary>What the places of a group have at first: whether there is anything, and each total.</summary>
    Start,

    /// <summary>What they have in the end, for the rows that have anything.</summary>
    Totals,

    /// <summary>What one side of a join says: the words of the key, and one column of the fact. See <see cref="Composing"/>.</summary>
    Pairs,
}

/// <summary>Something that a route ends in: the output of a rule, or a relation whose rows are stored.</summary>
/// <param name="Loop">The place of the loop that it is in, or 0.</param>
/// <param name="Drive">
/// In a round a rule runs once for each place where it reads what grows, and there this says which of these it is. The commands for each have
/// places of their own, so what is said of one says nothing of another. 0 outside of rounds.
/// </param>
[Fact(Combine.Any)] public readonly partial record struct Ending(Ref<Partition> In, int Step, int Loop, int Drive, Purpose Makes, Ref<Node> Output, Ref<Node> Relation);

/// <summary>That rows of a rule which one row of what its route begins with leads to may have different keys.</summary>
[Fact(Combine.Any)] public readonly partial record struct KeyVariesWithin(Ref<Node> Output);

/// <summary>A command with a kernel that goes over rows and stores something of them.</summary>
/// <param name="Drive">As for <see cref="Ending"/>.</param>
/// <param name="Rows">How many rows the kernel goes over.</param>
/// <param name="Over">On a graphics card, the last step before that goes over others. Its command Expand has put these rows there.</param>
/// <param name="Route">The relation whose route it runs, from the last step on that others have not run yet. Without one it goes over rows as they are.</param>
/// <param name="From">What the route begins with, or those rows.</param>
/// <param name="Makes">What it stores.</param>
/// <param name="For">For what: the output of a rule, the relation whose variables it stores, or the step whose ranges or keys.</param>
/// <param name="Number">Which of several things of that.</param>
[Fact(Combine.Any)] public readonly partial record struct Running(
    Ref<Partition> In, Time At, int Drive, CommandKind Do, KernelForm Form, Label Body, Label Rows, Ref<Node>? Over, Ref<Node>? Route, Ref<Node> From, Purpose Makes, Ref<Node> For, int Number);

[Stage(
    Reads = [
        typeof(Partition), typeof(DividedRule), typeof(OwnerIn), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(TypeColumn),
        typeof(KeyVaries), typeof(UsesVariable), typeof(TableColumn), typeof(Slot), typeof(RouteOf), typeof(RouteFrom), typeof(Has), typeof(NeededAfter), typeof(LastOver), typeof(LeavesOut), typeof(LeavesOutLast), typeof(Running), typeof(IsPlain), typeof(IsStored), typeof(IsNaming),
        typeof(Stores), typeof(Always), typeof(AlwaysGiven), typeof(Computes), typeof(WordsOfOrder), typeof(NeededTotal), typeof(PlacedGroup), typeof(IsComposed), typeof(Ending), typeof(GrownOf), typeof(GrownFact)])]
public static class Routing
{
    // The numbers of the commands for one node. Those of the rows that a step looks for come first: two for each of up to two sides.

    internal const int RangesOf = 4, ExpandedBy = 5, ResultOf = 8, StoredBy = 9;

    /// <summary>No route has as many for one node.</summary>
    const int MostOfRoute = 32;

    /// <summary>In place of the number of a drive: whoever has made the command says itself what its kernel does before it stores something.</summary>
    internal const int OwnDrive = 63;

    // Kernels.

    [Rule]
    static Facts<Ending> ByRules(Table<DividedRule> rules) =>
        from one in rules.Rows where !one.IsComposed from output in one.Rule.Root.Second where output.Kind == NodeKind.Emit from relation in one.Rule.Root.First
        select new Ending(one.In, one.Step, 0, 0, one.GoesToPlaces ? Purpose.Places : Purpose.Fact, output, relation);

    [Rule]
    static Facts<Ending> ByStored(Table<OwnerIn> rules, Table<IsStored> stored) =>
        from one in rules.Rows
        join rows in stored on one.Rule equals rows.Relation.Owner
        select new Ending(one.In, one.Step, 0, 0, Purpose.Variables, rows.Relation, rows.Relation);

    [Rule]
    static Facts<Ending> ByPlaces(Table<OwnerIn> rules, Table<PlacedGroup> groups) =>
        from one in rules.Rows
        join place in groups on one.Rule equals place.Group.Owner
        from input in place.Group.First
        select new Ending(one.In, one.Step, 0, 0, Purpose.Places, place.Group, input);

    // What every back end does in the same way.

    [Rule]
    static Facts<Running> Computing(Table<OwnerIn> rules, Table<Computes> all) =>
        from one in rules.Rows
        join computed in all on one.Rule equals computed.Of.Owner
        let place = Times.Of(computed.Of.Number, computed.Number)
        select new Running(one.In, new Time(one.Step, place, 0), 0, CommandKind.Apply, KernelForm.Each, BodyAt(place), computed.Rows, null, null, computed.Over, computed.Makes, computed.For, 0);

    [Rule]
    static Facts<Running> Naming(Table<OwnerIn> rules, Table<IsNaming> all) =>
        from one in rules.Rows
        join names in all on one.Rule equals names.Relation.Owner
        from first in names.Relation.RouteFrom
        let place = PlaceOf(names.Relation, StoredBy, 0)
        select new Running(one.In, new Time(one.Step, place, 0), 0, CommandKind.Apply, KernelForm.Each, BodyAt(place), Labels.RowsOf(first), null, names.Relation, first, Purpose.Variables, names.Relation, 0);

    [Rule]
    static Facts<Command> CommonCommands(Table<OwnerIn> rules, Table<Always> all) =>
        from one in rules.Rows
        join always in all on one.Rule equals always.Of.Owner
        select new Command(one.In, new Time(one.Step, Times.Of(always.Of.Number, always.Number), 0), always.Do, one.Rule);

    [Rule]
    static Facts<Argument> CommonArguments(Table<OwnerIn> rules, Table<AlwaysGiven> all) =>
        from one in rules.Rows
        join given in all on one.Rule equals given.Of.Owner
        select new Argument(one.In, new Time(one.Step, Times.Of(given.Of.Number, given.Number), 0), given.As, 0, 0, given.Place, given.Value, null);

    /// <summary>What makes the rows of a route.</summary>
    static CommandKind EndsWith(Target target, Ref<Node> relation, Purpose makes, bool isAddedUp) =>
        makes == Purpose.Places ? (target == Target.Cpu ? CommandKind.Produce : CommandKind.Update)
        : target == Target.Cpu ? (relation.LeavesOut || relation.LastOver is not null || isAddedUp ? CommandKind.Produce : CommandKind.Apply)
        : !relation.LeavesOutLast ? CommandKind.Apply
        : target == Target.Cuda ? CommandKind.Compact : CommandKind.Emplace;

    internal static KernelForm FormOf(CommandKind kind) => kind switch { CommandKind.Apply => KernelForm.Each, CommandKind.Produce => KernelForm.Stream, CommandKind.Compact => KernelForm.Compact, CommandKind.Update => KernelForm.SharedChange, _ => KernelForm.Storing };

    /// <summary>The parameter that has the first kernel of a command.</summary>
    internal static Parameter KernelOf(CommandKind kind) => (Parameter)(32 * (int)kind);

    internal static Label BodyAt(int place) => new(Parameter.ApplyKernel, place, 0);

    /// <summary>The place of one of the commands of a route.</summary>
    internal static int PlaceOf(Ref<Node> node, int number, int drive) => Times.Of(node.Number, NumberOf(number, drive));

    internal static int NumberOf(int number, int drive) => number + drive * MostOfRoute;

    static Time TimeOf(Ref<Ending> ending, int place) => ending.Loop > 0 ? new(ending.Step, ending.Loop, place) : new(ending.Step, place, 0);

    static Ref<Node>? OverOf(Target target, Ref<Node> relation) => target == Target.Cpu ? null : relation.LastOver;

    /// <summary>The rows that the last kernel of a route goes over.</summary>
    internal static Label RowsOf(Ref<Node>? over, Ref<Node> first, int drive) => over is { } step ? new(Parameter.ExpandExpanded, PlaceOf(step, ExpandedBy, drive), 0) : Labels.RowsOf(first);

    [Rule]
    static Facts<Running> Ends(Table<Ending> endings) =>
        from one in endings.Rows
        from first in one.Relation.RouteFrom
        let kind = EndsWith(one.In.Target, one.Relation, one.Makes, IsAddedUp(one))
        let place = PlaceOf(one.Output, StoredBy, one.Drive)
        let over = OverOf(one.In.Target, one.Relation)
        select new Running(
            one.In, TimeOf(one, place), one.Drive, kind, IsOneTotal(one) ? KernelForm.Total : IsRowTotal(one) ? KernelForm.RowTotal : FormOf(kind), BodyAt(place), RowsOf(over, first, one.Drive), over, Shaping.RouteOrNone(one.Relation), first, one.Makes, one.Output, 0);

    [Rule]
    static Facts<KeyVariesWithin> Within(Table<Ending> endings, Table<Inside> parts) =>
        from one in endings.Rows
        where one.Output.Kind == NodeKind.Emit
        from first in one.Relation.RouteFrom
        from fact in one.Output.Declared
        join part in parts.Rows on one.Output equals part.Of
        where part.Place < fact.Keys
        from variable in part.Part.UsesVariable
        where !first.Has.Contains(variable)
        select new KeyVariesWithin(one.Output);

    // Before rows are put next to each other, those of each are counted.
    [Rule]
    static Facts<Running> Counts(Table<Ending> endings) =>
        from one in endings.Rows
        where EndsWith(one.In.Target, one.Relation, one.Makes, false) == CommandKind.Emplace
        from first in one.Relation.RouteFrom
        let over = OverOf(one.In.Target, one.Relation)
        select new Running(
            one.In, TimeOf(one, PlaceOf(one.Output, ResultOf, one.Drive)), one.Drive, CommandKind.Apply, KernelForm.Counting, BodyAt(PlaceOf(one.Output, StoredBy, one.Drive)), RowsOf(over, first, one.Drive), over,
            one.Relation, first, one.Makes, one.Output, 0);

    [Rule]
    static Facts<Running> Ranges(Table<Ending> endings) =>
        from one in endings.Rows
        where one.In.Target != Target.Cpu
        from step in one.Relation.RouteOf
        where Shaping.GoesOver(step.Kind)
        from input in step.First
        from first in input.RouteFrom
        let place = PlaceOf(step, RangesOf, one.Drive)
        select new Running(
            one.In, TimeOf(one, place), one.Drive, CommandKind.Apply, KernelForm.Stage, BodyAt(place), RowsOf(input.LastOver, first, one.Drive), input.LastOver, Shaping.RouteOrNone(input), first, Purpose.Ranges,
            step, 0);

    /// <summary>The place of its command, by which what it makes is named.</summary>
    internal static int PlaceOf(Ref<Running> run) => run.At.Inside > 0 ? run.At.Inside : run.At.At;

    /// <summary>The rows that it makes.</summary>
    internal static Label RowsMadeBy(Ref<Running> run) => run.Do == CommandKind.Apply ? run.Rows : MadeBy(run.Do, PlaceOf(run));

    /// <summary>The same for a command that finds how many it makes.</summary>
    internal static Label MadeBy(CommandKind kind, int place) =>
        new(kind switch { CommandKind.Produce => Parameter.ProduceMade, CommandKind.Compact => Parameter.CompactMade, _ => Parameter.EmplaceMade }, place, 0);

    /// <summary>The time of the command after one.</summary>
    internal static Time After(Time time) => time.Inside > 0 ? new(time.Step, time.At, time.Inside + 1) : new(time.Step, time.At + 1, 0);

    // What they do.

    /// <summary>Whether what a kernel makes is about a rule, and not about what a repeat keeps.</summary>
    static bool IsOfRule(Purpose purpose) => purpose is not (Purpose.FactWords or Purpose.InOrder or Purpose.Depth or Purpose.FinalPlace or Purpose.IsAtDepth or Purpose.NextPlace or Purpose.IsLeft);

    [Rule] static Facts<Doing> Binds(Table<Running> runs) => from run in runs.Rows where run.Drive != OwnDrive && IsOfRule(run.Makes) && run.Makes is not (Purpose.Start or Purpose.Totals) select new Doing(run.In, run.Body, -1, Task.Bind, run.From, 0);

    static Task TaskFor(Ref<Running> run, Ref<Node> step) =>
        run.In.Target == Target.Cpu ? (Shaping.GoesOver(step.Kind) ? Task.GoOver : Task.Run)
        : Shaping.IsAfter(step, run.Over) ? Task.Run
        : !Shaping.GoesOver(step.Kind) ? Task.Define
        : run.Over == step ? Task.Enter : Task.At;

    [Rule]
    static Facts<Doing> Steps(Table<Running> runs) =>
        from run in runs.Rows
        where run.Drive != OwnDrive
        from route in run.Route
        from step in route.RouteOf
        let task = TaskFor(run, step)
        select new Doing(run.In, run.Body, step.Number, task, step, task is Task.Enter or Task.At ? PlaceOf(step, ExpandedBy, run.Drive) : 0);

    static Task TaskFor(Purpose purpose) => purpose switch
    {
        Purpose.Ranges => Task.StoreRange,
        Purpose.Keys => Task.GiveKeys,
        Purpose.FactWords => Task.GiveWordsOfFact,
        Purpose.InOrder => Task.GiveInOrder,
        Purpose.Depth => Task.GiveDepth,
        Purpose.IsAtDepth => Task.GiveIsAtDepth,
        Purpose.IsLeft => Task.GiveIsLeft,
        Purpose.NextPlace => Task.GiveNextPlace,
        Purpose.FinalPlace => Task.GiveFinalPlace,
        Purpose.Members => Task.GiveMembers,
        Purpose.Reference => Task.GiveReference,
        Purpose.KeysInRounds => Task.GiveWordsOfKeys,
        Purpose.Places => Task.GiveToPlace,
        Purpose.Value => Task.GiveValue,
        Purpose.Words => Task.GiveWords,
        Purpose.Amount => Task.GiveAmount,
        Purpose.Start => Task.GiveStart,
        Purpose.Totals => Task.GiveTotals,
        Purpose.Pairs => Task.GiveSide,
        _ => Task.GiveFact,
    };

    /// <summary>The place of what comes after all steps.</summary>
    internal const int AfterSteps = 1 << 30;

    [Rule]
    static Facts<Doing> Results(Table<Running> runs) =>
        from run in runs.Rows where run.Makes != Purpose.Variables select new Doing(run.In, run.Body, AfterSteps, TaskFor(run.Makes), run.For, run.Number);

    [Rule]
    static Facts<Doing> VariablesGiven(Table<Running> runs) =>
        from run in runs.Rows
        where run.Makes == Purpose.Variables
        from variable in run.For.Stores
        select new Doing(run.In, run.Body, AfterSteps + variable.Operator, Task.GiveVariable, variable, run.For.Number);

    // Commands and their arguments.

    [Rule] static Facts<Command> Commands(Table<Running> runs) => from run in runs.Rows select new Command(run.In, run.At, run.Do, IsOfRule(run.Makes) ? run.For.Owner : null);

    /// <summary>What a command with a kernel is given besides what it writes. The rows always come after the kernel.</summary>
    static Handed ArgumentOf(Ref<Running> run, int number) => number switch
    {
        0 => Hand.Kernel(run.Form, run.Body),
        1 => Hand.Count(run.Rows),
        2 => run.Do == CommandKind.Apply ? Hand.Number(1) : Hand.ColumnsRead(),
        3 => run.Do == CommandKind.Apply ? Hand.ColumnsRead() : Hand.CountsRead(),
        4 => run.Do == CommandKind.Update ? Hand.Nothing() : run.Do == CommandKind.Apply ? Hand.CountsRead() : run.Do == CommandKind.Emplace ? (run.Form == KernelForm.CountingAndStoring ? Hand.NewColumn(Stored.Narrow) : Hand.Column(new Label(Parameter.ApplyWrites, PlaceOf(run) - 1, 1))) : run.Do == CommandKind.Chain ? Hand.Nothing() : Hand.NewCount(),
        5 => run.Do == CommandKind.Emplace ? Hand.NewCount() : run.Do == CommandKind.Chain ? Hand.NewColumn(Stored.Narrow) : Hand.Nothing(),
        6 => run.Do == CommandKind.Chain ? Hand.NewColumn(Stored.Narrow) : Hand.Nothing(),
        7 => run.Do == CommandKind.Emplace ? Hand.Flag(run.Form == KernelForm.CountingAndStoring) : run.Do == CommandKind.Produce ? Hand.Flag(IsSet(run)) : Hand.Nothing(),
        8 => run.Do != CommandKind.Produce ? Hand.Nothing() : IsClaimed(run) && run.For.GrownOf is { } fact ? Hand.Grown(fact.Number) : Hand.Number(-1),
        9 => run.Do != CommandKind.Produce ? Hand.Nothing() : IsClaimed(run) && run.For.GrownOf is { } grown ? Hand.KernelMade(Repeating.WordsAtFirst(grown)) : Hand.Number(-1),
        // Said by its name, and only where it holds, so that a command without it is as before.
        10 => run.Do == CommandKind.Produce ? Hand.Number(Folds(run)) : Hand.Nothing(),
        _ => Hand.Nothing(),
    };

    /// <summary>
    /// Whether the table of a fact takes the rows of a command as they are made, so that one which says nothing new is never written. So it is
    /// with what a rule makes in a round, on a CPU, if a hash finds the facts: most of what a rule makes then may be there already. Facts that
    /// are about a row are found without one, and there is at most one of each; how deep a nested fact is, a merge looks at first.
    /// </summary>
    static bool IsClaimed(Ref<Running> run) =>
        run.In.Target == Target.Cpu && run.Do == CommandKind.Produce && run.Makes == Purpose.Fact && run.At.Inside > 0 && run.For.GrownOf is { } fact && fact.Fact.Nesting == 0
        && (Repeating.AboutRowsOf(fact.Fact) is null || fact.Fact.Combine == Combining.Union);

    /// <summary>Whether a row that is made twice counts once, because what is made of all of them says no more.</summary>
    /// <remarks>Not in a loop: what grows takes each row in once as it merges, and finding twice the same ones first costs more than it saves.</remarks>
    static bool IsSet(Ref<Running> run) =>
        run.In.IsSolved && run.Makes == Purpose.Fact && (run.From.Kind == NodeKind.FactOf || (run.Route is { } route && route.LastOver is not null)) && run.For.Declared is { } fact && fact.Combine != Combining.Sum && run.At.Inside == 0;

    /// <summary>
    /// What may be kept of rows with the same key, as <see cref="Parallel.Produce"/> numbers it. Rows of a Sum fact say no more than their
    /// total, those of a Min or Max fact no more than the smallest or largest, and those of an Any fact without a value no more than one of
    /// them, so only that need be kept (CANOPY.md 8.4, tables exist only when needed). Whole numbers give the same in any order.
    /// </summary>
    internal static int FoldOf(Ref<Declared> fact)
    {
        if (fact.Nesting != 0 || fact.Limit != 0) return 0;
        if (fact.Combine == Combining.Any) return fact.Columns.Count == fact.Keys ? 4 : 0;
        if (fact.Columns.Count != fact.Keys + 1 || fact.Columns.At(fact.Keys) is not { } value) return 0;

        // A row is kept by its number, in whose order rows are.
        if (value.Type.Form == TypeForm.Ref) return fact.Combine == Combining.Min ? 2 : fact.Combine == Combining.Max ? 3 : 0;
        if (value.Type.Form != TypeForm.Primitive) return 0;
        var kind = value.Type.Primitive;
        if (fact.Combine == Combining.Sum) return kind is Primitive.I32 or Primitive.U32 or Primitive.I64 or Primitive.U64 ? 1 : 0;
        if (kind is Primitive.F32 or Primitive.F64 or Primitive.Bool) return 0;

        // Shorter numbers are kept as ones of 32 bits, where none is negative that has no sign.
        var isUnsigned = kind is Primitive.U32 or Primitive.U64;
        return fact.Combine == Combining.Min ? isUnsigned ? 5 : 2 : fact.Combine == Combining.Max ? isUnsigned ? 6 : 3 : 0;
    }

    /// <summary>
    /// What each core keeps of the rows of a command with the same key. A command whose rows that are there twice are left out keeps one of
    /// those that say nothing but their key already.
    /// </summary>
    static int Folds(Ref<Running> run) =>
        run.Makes == Purpose.Fact && run.At.Inside == 0 && run.For.Declared is { } fact && (FoldOf(fact) != 4 || !IsSet(run)) ? FoldOf(fact) : 0;

    /// <summary>
    /// Whether the rows of a rule are added up in the kernel that makes them, although it leaves none out: on a processor, where one command
    /// with a small table for each core takes the place of one that writes every row and one that groups them. Facts whose key is a row go to
    /// its place.
    /// </summary>
    static bool IsAddedUp(Ref<Ending> one) =>
        one.In.Target == Target.Cpu && one.Makes == Purpose.Fact && one.Loop == 0 && one.Output.Declared is { } fact && FoldOf(fact) != 0 && IsKeyedByValues(fact);

    /// <summary>
    /// Whether all that a rule makes on a processor becomes one row: its key is written there, and what is said of it is a sum, or the least or the most. Then nothing has to be written for each,
    /// and no table is asked. A rule without steps that go over other rows goes over several at once, and those that it keeps are put together so.
    /// </summary>
    static bool IsOneTotal(Ref<Ending> one) => !one.Output.KeyVaries && IsTotal(one);

    /// <summary>Whether all that a row leads to becomes one row, because only the row says its key. Then its total is at hand until the row is done, and a row is written for each row and not for each match.</summary>
    static bool IsRowTotal(Ref<Ending> one) => one.Output.KeyVaries && !one.Output.KeyVariesWithin && IsTotal(one);

    static bool IsTotal(Ref<Ending> one) =>
        one.In.Target == Target.Cpu && one.Makes == Purpose.Fact && one.Loop == 0 && one.Relation.LastOver is not null
        && one.Output.Declared is { } fact && FoldOf(fact) is 1 or 2 or 3 && HasShortKey(fact);

    /// <summary>Whether the key of a fact is at most three numbers of 32 bits, as one row that all are put together in has it.</summary>
    internal static bool HasShortKey(Ref<Declared> fact) => fact.Keys is > 0 and <= 3 && IsShort(fact.Columns.At(0)) && IsShort(fact.Columns.At(fact.Keys / 2)) && IsShort(fact.Columns.At(fact.Keys - 1));

    static bool IsShort(Ref<Field>? column) => column is { } one && one.Type.Form == TypeForm.Primitive && one.Type.Primitive is Primitive.I32 or Primitive.U32;

    /// <summary>Whether neither of the first two columns of the key is a row.</summary>
    internal static bool IsKeyedByValues(Ref<Declared> fact) =>
        fact.Columns.At(0) is { } first && first.Type.Form != TypeForm.Ref && (fact.Keys < 2 || (fact.Columns.At(1) is { } second && second.Type.Form != TypeForm.Ref));

    [Rule]
    static Facts<Argument> Given(Table<Running> runs) =>
        from run in runs.Rows
        from slot in run.In.Slots.Part(0, 11).Rows
        let value = ArgumentOf(run, slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(run.In, run.At, KernelOf(run.Do) + slot.Number, 0, 0, 0, value, null);

    internal static Parameter WritesOf(CommandKind kind) => kind switch
    {
        CommandKind.Apply => Parameter.ApplyWrites,
        CommandKind.Produce => Parameter.ProduceWrites,
        CommandKind.Compact => Parameter.CompactWrites,
        CommandKind.Chain => Parameter.ChainWords,
        _ => Parameter.EmplaceWrites,
    };

    [Rule]
    static Facts<Argument> FactsWritten(Table<Running> runs, Table<TableColumn> columns) =>
        from run in runs.Rows
        where run.Makes is Purpose.Fact or Purpose.InOrder && run.Form != KernelForm.Counting
        from fact in run.For.Declared
        join column in columns.Rows on fact equals column.Table
        select new Argument(run.In, run.At, WritesOf(run.Do), 0, 0, Labels.PartOf(column.Column, column.Leaf), Hand.NewColumn(column.As), null);

    [Rule]
    static Facts<Argument> VariablesWritten(Table<Running> runs, Table<TypeColumn> columns) =>
        from run in runs.Rows
        where run.Makes == Purpose.Variables && run.Form != KernelForm.Counting
        from variable in run.For.Stores
        from type in variable.Type
        join column in columns.Rows on type equals column.Type
        select new Argument(run.In, run.At, WritesOf(run.Do), 0, 0, Labels.PartOf(variable.Operator, column.Leaf), Hand.NewColumn(column.As), null);

    [Rule]
    static Facts<Argument> MembersWritten(Table<Running> runs) =>
        from run in runs.Rows
        where run.Makes == Purpose.Members && run.Form != KernelForm.Counting
        from slot in run.In.Slots.Part(1, 2).Rows
        select new Argument(run.In, run.At, Parameter.EmplaceWrites, 0, 0, slot.Number, Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Argument> ValuesWritten(Table<Running> runs, Table<TypeColumn> columns) =>
        from run in runs.Rows
        where run.Makes == Purpose.Value
        from type in run.For.Type
        join column in columns.Rows on type equals column.Type
        select new Argument(run.In, run.At, Parameter.ApplyWrites, 0, 0, Labels.PartOf(0, column.Leaf), Hand.NewColumn(column.As), null);

    [Rule]
    static Facts<Argument> WordsWritten(Table<Running> runs) =>
        from run in runs.Rows
        where run.Makes == Purpose.Words
        from slot in run.In.Slots.Part(1, (int)run.For.WordsOfOrder).Rows
        select new Argument(run.In, run.At, Parameter.ApplyWrites, 0, 0, slot.Number, Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Argument> OnesWritten(Table<Running> runs) =>
        from run in runs.Rows
        where run.Makes is Purpose.Amount or Purpose.Start
        select new Argument(run.In, run.At, Parameter.ApplyWrites, 0, 0, 1, Hand.NewColumn(run.Makes == Purpose.Amount ? Stored.Wide : Stored.Narrow), null);

    static bool IsSum(Ref<Node> total) => (Combining)total.Operator == Combining.Sum;

    // The first place says whether there is anything.
    [Rule]
    static Facts<Argument> StartsWritten(Table<Running> runs, Table<NeededTotal> totals) =>
        from run in runs.Rows
        where run.Makes == Purpose.Start
        join one in totals on run.For equals one.Group
        select new Argument(run.In, run.At, Parameter.ApplyWrites, 0, 0, 2 + one.Place, Hand.NewColumn(IsSum(one.Total) ? Stored.Wide : Stored.Narrow), null);

    [Rule]
    static Facts<Argument> TotalsWritten(Table<Running> runs, Table<NeededTotal> totals, Table<TypeColumn> columns) =>
        from run in runs.Rows
        where run.Makes == Purpose.Totals
        join one in totals on run.For equals one.Group
        from result in one.Total.First
        from type in result.Type
        join column in columns.Rows on type equals column.Type
        select new Argument(run.In, run.At, Parameter.ApplyWrites, 0, 0, Labels.PartOf(one.Place, column.Leaf), Hand.NewColumn(IsSum(one.Total) ? Stored.Wide : column.As), null);

    // Places.

    static Parameter ChangesOf(CommandKind kind) => kind == CommandKind.Produce ? Parameter.ProduceChanges : Parameter.UpdateChanges;

    static bool SaysItself(Ref<Declared> fact) => fact.Combine == Combining.Only && fact.Columns.At(fact.Keys) is { } value && value.Type.Form == TypeForm.Ref;

    // A reference says by itself whether it is there.
    [Rule]
    static Facts<Argument> IsThereChanged(Table<Running> runs) =>
        from run in runs.Rows
        where run.Makes == Purpose.Places
        from fact in run.For.Declared
        where !SaysItself(fact)
        select new Argument(run.In, run.At, ChangesOf(run.Do), 0, 0, 1000, Hand.Column(new Label(Parameter.PlaceIsThere, fact.Number, 0)), null);

    [Rule]
    static Facts<Argument> PlacesChanged(Table<Running> runs, Table<TypeColumn> columns) =>
        from run in runs.Rows
        where run.Makes == Purpose.Places
        from fact in run.For.Declared
        from value in fact.Columns.Part(fact.Keys, 1).Rows
        join column in columns.Rows on value.Type equals column.Type
        select new Argument(run.In, run.At, ChangesOf(run.Do), 0, 0, column.Leaf + 1, Hand.Column(new Label(Parameter.PlaceValue, fact.Number, column.Leaf + 1)), null);

    [Rule]
    static Facts<Argument> GroupChanged(Table<Running> runs) =>
        from run in runs.Rows
        where run.Makes == Purpose.Places && run.For.Kind == NodeKind.Group
        select new Argument(run.In, run.At, ChangesOf(run.Do), 0, 0, 1000, Hand.Column(new Label(Parameter.ApplyWrites, Times.Of(run.For.Number, 0), 1)), null);

    [Rule]
    static Facts<Argument> TotalsChanged(Table<Running> runs, Table<NeededTotal> totals) =>
        from run in runs.Rows
        where run.Makes == Purpose.Places
        join one in totals on run.For equals one.Group
        select new Argument(run.In, run.At, ChangesOf(run.Do), 0, 0, 2 + one.Place, Hand.Column(new Label(Parameter.ApplyWrites, Times.Of(run.For.Number, 0), 2 + one.Place)), null);

    // Where the rows of each begin and how many there are, or only that.
    [Rule]
    static Facts<Argument> RangesWritten(Table<Running> runs) =>
        from run in runs.Rows
        where run.Form is KernelForm.Counting or KernelForm.Stage
        from slot in run.In.Slots.Part(1, run.Form == KernelForm.Stage ? 2 : 1).Rows
        select new Argument(run.In, run.At, Parameter.ApplyWrites, 0, 0, slot.Number, Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Command> Expanding(Table<Running> runs) => from run in runs.Rows where run.Form == KernelForm.Stage select new Command(run.In, After(run.At), CommandKind.Expand, run.For.Owner);

    // What comes out.

    [Rule]
    static Facts<MadeFacts> Made(Table<Running> runs) =>
        from run in runs.Rows where (run.Makes == Purpose.Fact || (run.Makes == Purpose.Places && run.Do == CommandKind.Produce && run.For.Kind == NodeKind.Emit)) && run.Form != KernelForm.Counting
        select new MadeFacts(run.In, run.At, run.For, RowsMadeBy(run), new Label(WritesOf(run.Do), PlaceOf(run), 0), IsClaimed(run));

    [Rule]
    static Facts<AlsoCalled> RowsStored(Table<Running> runs) =>
        from run in runs.Rows where run.Makes == Purpose.Variables && run.Form != KernelForm.Counting && !run.For.IsPlain select new AlsoCalled(run.In, Labels.RowsOf(run.For), RowsMadeBy(run));

    [Rule]
    static Facts<AlsoCalled> VariablesStored(Table<Running> runs, Table<TypeColumn> columns) =>
        from run in runs.Rows
        where run.Makes == Purpose.Variables && run.Form != KernelForm.Counting
        from variable in run.For.Stores
        from type in variable.Type
        join column in columns.Rows on type equals column.Type
        select new AlsoCalled(
            run.In, new Label(Parameter.RelationColumn, run.For.Number, Labels.PartOf(variable.Operator, column.Leaf)), new Label(WritesOf(run.Do), PlaceOf(run), Labels.PartOf(variable.Operator, column.Leaf)));
}

/// <summary>Divides the rules of plans.</summary>
[Pipeline(
    Inputs = [
        typeof(Chosen),
        typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(Slot), typeof(Partition), typeof(DividedRule), typeof(GrownFact),
        typeof(TypeColumn), typeof(TableColumn), typeof(SideOfStep), typeof(Digits), typeof(FactIn), typeof(CoveredBy), typeof(ChildrenOf), typeof(Joined), typeof(ClimbedBy), typeof(CarriedCount), typeof(SolutionStates),
        typeof(PieceRow), typeof(PieceList), typeof(WritesBytes), typeof(MadeEarlier), typeof(RuleIn), typeof(RepeatStep), typeof(InPlace), typeof(byte)],
    Stages = [
        typeof(FindingOneWords), typeof(PairOrder), typeof(Beginning), typeof(StateCounting), typeof(MachineTabling), typeof(Fills), typeof(Widths), typeof(PiecesPlaced), typeof(PiecesCounted), typeof(WayFinding), typeof(Preferring), typeof(Shaping), typeof(WaitFinding), typeof(UnitingFirst), typeof(MetJoins), typeof(KeptLists), typeof(Pairing), typeof(Meeting), typeof(ClosingNames), typeof(Closing), typeof(TellingClosures), typeof(Composing), typeof(StoringRanges), typeof(Arranging), typeof(Flowing), typeof(Repeating), typeof(FlowParting), typeof(Unfolding), typeof(Routing),
        typeof(Collecting), typeof(FlowTables), typeof(FlowLayout), typeof(Climbing), typeof(Carrying), typeof(FoldDividing), typeof(AlongRows), typeof(SpreadDividing), typeof(SpreadTelling), typeof(SpreadForms), typeof(Uniting), typeof(UnitedReading), typeof(UnitedTelling), typeof(ChangingPlaces), typeof(PlacingClosures), typeof(Completing), typeof(ByteWriting), typeof(PairSharing),
        typeof(TreeReading), typeof(TreeWriting), typeof(TreeTelling), typeof(SolvedReading), typeof(CarryTelling), typeof(ClassTelling), typeof(ResultTelling), typeof(GivingTelling), typeof(Arrivals), typeof(NestingOfBodies), typeof(BodyTelling), typeof(NestingOfTables), typeof(TableTelling), typeof(MakingKernels), typeof(FindingBegun), typeof(TellingBegun), typeof(GivingClosures), typeof(FindingFlowIndexes)],
    Outputs = [
        typeof(Command), typeof(Argument), typeof(Doing), typeof(AlsoCalled), typeof(NamedAs), typeof(Keeps), typeof(NeededTotal), typeof(MadeFacts), typeof(SideRows), typeof(SearchedBy), typeof(SideStep), typeof(HeldFor),
        typeof(ResultAlong), typeof(Folding), typeof(FoldedResult), typeof(FoldLast), typeof(FoldedInto), typeof(HasMaps), typeof(LeavesOutRow), typeof(HasTooManyStates), typeof(DriveOf), typeof(Finishing), typeof(PlacePart), typeof(CountedPart), typeof(FlowStageOf), typeof(FlowKernelOf), typeof(FlowRecord), typeof(FlowColumnAt), typeof(FlowPartAt), typeof(FlowSourceAt), typeof(FlowTurn), typeof(FlowDiffers), typeof(FlowCounted), typeof(FlowHeldWord), typeof(FlowShape), typeof(FlowTasks),
        typeof(MadeTable), typeof(SpreadRepeat), typeof(UnitedRepeat), typeof(HandedTo), typeof(UsesBucketsOf), typeof(IsSmoothAlong), typeof(IsTabled), typeof(IsReadAfter), typeof(TabledBy), typeof(ClassedBy), typeof(WaitsOn),
        typeof(PieceWidth), typeof(PieceAt), typeof(StatesIn), typeof(Reckoning), typeof(Binding), typeof(Happens), typeof(Supposed), typeof(Walks), typeof(Closure), typeof(SpreadPart), typeof(SpreadUse), typeof(SpreadNumbered), typeof(SpreadVariant), typeof(SharedPairs), typeof(MadeAs), typeof(FoldPass), typeof(BegunAt), typeof(IsInItsFlow), typeof(BackEnd)])]
public static partial class RuleDividing;
