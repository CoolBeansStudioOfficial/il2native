using Canopy.Compiler.Cuda;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Repeats that a few kernels make for all rules together. Rounds that find little take as long as starting all of their kernels, and most rules
// find nothing in most rounds. So on a card whose threads go on whatever others do, one kernel stays until nothing is left. Whoever takes a new
// fact goes through every rule that reads it, and what that gives is a new fact for others to take. A fact can be found before it is taken, so
// of two that belong together whoever comes later finds the other one. The facts of a repeat only grow, so the order in which they come makes no
// difference. If a value improves, its row is taken again. What was found with the value before still holds, because what rules give only gets
// better too. Where threads may not wait for each other there are rounds, but with the same few kernels for all rules and facts together.

/// <summary>That the rules of a repeat cannot all be in the same kernels.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsLoop(Ref<Together> In);

/// <summary>That a fact of it has a value that can improve.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasBetterValues(Ref<Together> In);

/// <summary>That a rule of it asks whether a set has a member.</summary>
[Fact(Combine.Any)] public readonly partial record struct AsksForMembers(Ref<Together> In);

/// <summary>How many facts, rules and places where these begin a repeat has.</summary>
[Fact(Combine.Sum)] public readonly partial record struct UsesIn(Ref<Together> In, long Number);

/// <summary>A repeat with a loop, whose rules each have kernels of their own, and one without.</summary>
[Fact(Combine.Any)] public readonly partial record struct RoundRepeat(Ref<Partition> In, int Step, Ref<Together> Rules, Range<GrownFact> Grows);

[Fact(Combine.Any)] public readonly partial record struct FlowRepeat(Ref<Partition> In, int Step, Ref<Together> Rules, Range<GrownFact> Grows);

[Fact(Combine.Any)] public readonly partial record struct IsWithoutLoop(Ref<DividedRepeat> Repeat);

/// <summary>The same for the rule from where it begins.</summary>
/// <param name="Over">The number of the last thing before that goes over others, whose rows it is for. -1 for the first part.</param>
[Fact(Combine.Any)] public readonly partial record struct FlowStretch(Ref<Driving> Of, Ref<Node> End, int Over);

/// <summary>A part of a rule in such a kernel. Wherever a row meets several others one part ends, and the next one is for each of them, so that threads can share those.</summary>
/// <param name="Of">The fact that the rule begins with, or nothing if it begins with rows that are known before.</param>
/// <param name="Drive">Which of the ways it is that rules begin.</param>
/// <param name="End">The number of the step before which it ends, or that of the rule. It orders the parts.</param>
[Fact(Combine.Any)] public readonly partial record struct FlowPart(Ref<Partition> In, int Step, Ref<GrownFact>? Of, Ref<Node> Read, int Drive, int End, Label Body);

[Stage(
    Reads = [
        typeof(Partition), typeof(DividedRepeat), typeof(GrownFact), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot),
        typeof(GrownOf), typeof(StillGrows), typeof(BeginsAnew), typeof(BeginsAt), typeof(DriveOf), typeof(ComesFrom), typeof(ComesFromSecond), typeof(OverBefore), typeof(NeedsFacts), typeof(IsOnlyGoneThrough)])]
public static class Flowing
{
    static bool IsOneByOne(Ref<Declared> fact) =>
        fact.Limit == 0 && (fact.Combine is Combining.Union or Combining.Only || (fact.Combine == Combining.Any && fact.Keys == fact.Columns.Count));

    static bool IsNumber(Ref<Typed> type) => type.Form == TypeForm.Ref || (type.Form == TypeForm.Optional
        ? type.Of is { } inside && inside.Form == TypeForm.Ref
        : type.Form is TypeForm.Primitive or TypeForm.Named && type.Fields.Count == 0 && type.Primitive is Primitive.I32 or Primitive.U32 or Primitive.I64 or Primitive.U64);

    /// <summary>Whether a fact has a value of which a card can keep the best of two in one step.</summary>
    internal static bool Improves(Ref<Declared> fact) =>
        fact.Limit == 0 && fact.Nesting == 0 && fact.Combine is Combining.Min or Combining.Max && fact.Columns.Count == fact.Keys + 1 && fact.Columns.At(fact.Keys) is { } value && IsNumber(value.Type);

    [Rule] static Facts<NeedsLoop> ByFacts(Table<GrownFact> facts) => from fact in facts.Rows where !IsOneByOne(fact.Fact) && !Improves(fact.Fact) select new NeedsLoop(fact.In);

    [Rule] static Facts<HasBetterValues> Better(Table<GrownFact> facts) => from fact in facts.Rows where Improves(fact.Fact) select new HasBetterValues(fact.In);

    [Rule] static Facts<NeedsLoop> ByRules(Table<BeginsAnew> rules) => from one in rules select new NeedsLoop(one.Rule.In);

    [Rule] static Facts<AsksForMembers> Asking(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.SetContains && node.Owner.In.IsRepeat select new AsksForMembers(node.Owner.In);

    [Rule] static Facts<UsesIn> CountFacts(Table<GrownFact> facts) => from fact in facts.Rows select new UsesIn(fact.In, 1);

    [Rule] static Facts<UsesIn> CountRules(Table<Owner> rules) => from rule in rules.Rows where rule.In.IsRepeat && rule.Kind == OwnerKind.Rule select new UsesIn(rule.In, 1);

    [Rule] static Facts<UsesIn> CountReads(Table<BeginsAt> reads) => from read in reads where !Beginning.IsAll(read.Read) select new UsesIn(read.Read.Owner.In, 1);

    /// <summary>The most facts that a repeat without rounds may have, and how often rules may read them. In each step, a thread looks for work for each fact, and there is room for a task for each use.</summary>
    const int MostFacts = 48, MostUses = 200;

    static bool Flows(Ref<DividedRepeat> repeat) =>
        repeat.In.Target != Target.Cpu && repeat.In.IsSolved && !repeat.Rules.NeedsLoop && (repeat.In.Target == Target.Cuda || (!repeat.Rules.AsksForMembers && !repeat.Rules.HasBetterValues))
        && repeat.Grows.Count <= MostFacts && repeat.Rules.UsesIn <= MostUses;

    [Rule] static Facts<RoundRepeat> InRounds(Table<DividedRepeat> repeats) => from repeat in repeats.Rows where !Flows(repeat) select new RoundRepeat(repeat.In, repeat.Step, repeat.Rules, repeat.Grows);

    [Rule] static Facts<FlowRepeat> AtOnce(Table<DividedRepeat> repeats) => from repeat in repeats.Rows where Flows(repeat) select new FlowRepeat(repeat.In, repeat.Step, repeat.Rules, repeat.Grows);

    [Rule] static Facts<IsWithoutLoop> Without(Table<DividedRepeat> repeats) => from repeat in repeats.Rows where Flows(repeat) select new IsWithoutLoop(repeat);

    [Rule]
    static Facts<Command> Commands(Table<FlowRepeat> repeats) =>
        from repeat in repeats
        select new Command(repeat.In, new Time(repeat.Step, Repeating.Loop(repeat.Step), 0), repeat.In.Target == Target.Cuda ? CommandKind.Flow : CommandKind.Advance, null);

    /// <summary>In place of the place of a loop: what a rule does is part of the kernels for all.</summary>
    internal const int AtOncePlace = -1;
}

/// <summary>What the parts of rules do in such kernels.</summary>
/// <summary>A body of a part of such a rule. It is given the rows that were met before it, and a new row is the one that it is at.</summary>
[Fact(Combine.Any)] public readonly partial record struct AtOnceBody(Ref<Partition> In, Label Body);

[Stage(
    Reads = [
        typeof(Partition), typeof(GrownFact), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot), typeof(GrownOf),
        typeof(StillGrows), typeof(ComesFrom), typeof(ComesFromSecond), typeof(OverBefore), typeof(IsOnlyGoneThrough), typeof(Driving), typeof(BeginsAnew)])]
public static class FlowParting
{
    // Parts end where stretches do on a graphics card, but whoever finds rows one after another leaves them to others too.

    [Rule]
    static Facts<FlowStretch> ToSteps(Table<Driving> drives, Table<OverBefore> overs) =>
        from drive in drives.Rows
        where drive.Loop == Flowing.AtOncePlace
        join over in overs on drive.Read equals over.Read
        where over.Step.Kind == NodeKind.Rule || Beginning.GoesOver(over.Step, over.Read)
        select new FlowStretch(drive, over.Step, over.Number);

    [Rule]
    static Facts<FlowStretch> ToFirst(Table<Driving> drives) =>
        from drive in drives.Rows where drive.Loop == Flowing.AtOncePlace && Beginning.FindsRows(drive.Read, drive.Leaf) select new FlowStretch(drive, drive.Leaf, -1);

    const int FlowedBy = 12;

    static Label BodyOf(Ref<FlowStretch> stretch) => new(Parameter.FlowKernel, Routing.PlaceOf(stretch.End, FlowedBy, stretch.Of.Drive), 0);

    [Rule]
    static Facts<FlowPart> Parts(Table<FlowStretch> stretches) =>
        from stretch in stretches.Rows
        select new FlowPart(
            stretch.Of.In, stretch.Of.Step, Beginning.IsAll(stretch.Of.Read) ? null : stretch.Of.Read.GrownOf, stretch.Of.Read, stretch.Of.Drive, stretch.End.Number, BodyOf(stretch));

    [Rule] static Facts<AtOnceBody> Bodies(Table<FlowStretch> stretches) => from stretch in stretches.Rows select new AtOnceBody(stretch.Of.In, BodyOf(stretch));

    static Task TaskFor(int number, int over, bool goesOver) => number > over ? Task.Run : !goesOver ? Task.Define : number == over ? Task.Enter : Task.At;

    [Rule]
    static Facts<Doing> Begins(Table<FlowStretch> stretches) =>
        from stretch in stretches.Rows
        where stretch.End != stretch.Of.Leaf
        select new Doing(
            stretch.Of.In, BodyOf(stretch), -1,
            Beginning.FindsRows(stretch.Of.Read, stretch.Of.Leaf) ? TaskFor(stretch.Of.Leaf.Number, stretch.Over, true) : Beginning.IsAll(stretch.Of.Read) ? Task.Bind : Task.BindNew, stretch.Of.Read, 0);

    static int TurnOf(Ref<Node> step, Ref<Node> leaf) => step.Kind == NodeKind.Join && step.ComesFromSecond.Contains(leaf) ? -1 : 0;

    [Rule]
    static Facts<Doing> Steps(Table<FlowStretch> stretches, Table<ComesFrom> steps) =>
        from stretch in stretches.Rows
        join step in steps on stretch.Of.Leaf equals step.Leaf
        where step.Step.Number < stretch.End.Number
        select new Doing(
            stretch.Of.In, BodyOf(stretch), step.Step.Number,
            Beginning.GivesMember(step.Step, stretch.Of.Read) ? Task.DefineMember : TaskFor(step.Step.Number, stretch.Over, Shaping.GoesOver(step.Step.Kind)), step.Step, TurnOf(step.Step, stretch.Of.Leaf));

    /// <summary>What a part ends with: the rows that the next one is for, or a fact.</summary>
    [Rule]
    static Facts<Doing> Ends(Table<FlowStretch> stretches) =>
        from stretch in stretches.Rows
        from output in stretch.Of.Read.Owner.Root.Second
        select new Doing(
            stretch.Of.In, BodyOf(stretch), Routing.AfterSteps, stretch.End.Kind == NodeKind.Rule ? Task.PutIn : Task.HandOn,
            stretch.End.Kind == NodeKind.Rule ? output : stretch.End == stretch.Of.Leaf ? stretch.Of.Read : stretch.End, TurnOf(stretch.End, stretch.Of.Leaf));
}
