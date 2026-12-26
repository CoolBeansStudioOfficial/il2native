using Canopy.Compiler.Division;

namespace Canopy.Compiler.Rules;

// The body of the apply that finds the links of a closure. It goes over the rows of the join's side that has them, does what that side still
// does with a row, and stores the ends of the row's link. Names that the rule gives after the join may be among the ends.

/// <summary>A name that the rule of a closure gives after its join.</summary>
[Fact(Combine.Any)] public readonly partial record struct ClosureName(Ref<Partition> In, int Step, Ref<Node> Let);

[Repeat(BoundedBy = "how many names a rule gives")]
static class ClosureNames
{
    [Rule]
    static Facts<ClosureName> Top(Table<Closure> all) =>
        from one in all from rows in one.Rule.Root.First where rows.Kind == NodeKind.Let select new ClosureName(one.In, one.Step, rows);

    [Rule]
    static Facts<ClosureName> Below(Table<ClosureName> all) =>
        from one in all from input in one.Let.First where input.Kind == NodeKind.Let select new ClosureName(one.In, one.Step, input);
}

static class ClosureBodies
{
    // The marks of the two ends and of the row at hand, and a time that is after all that says what names mean.
    const int Here = 2, Last = 1 << 20;

    static Mark Of(int role) => new(Marks.OfTable, role);

    static Label Nowhere() => new(Parameter.RowNumber, 0, 0);

    [Rule]
    static Facts<Doing> Rows(Table<Closure> all, Table<SideRows> sides) =>
        from one in all
        join side in sides.Rows on new { User = one.Join, Number = one.Side } equals new { side.User, side.Number }
        select new Doing(one.In, one.Body, -1, Task.Bind, side.From, 0);

    [Rule]
    static Facts<Doing> Steps(Table<Closure> all, Table<SideStep> steps) =>
        from one in all
        join step in steps.Rows on new { User = one.Join, Number = one.Side } equals new { step.User, step.Number }
        select new Doing(one.In, one.Body, step.Step.Number, Task.Define, step.Step, 0);

    [Rule]
    static Facts<Doing> Names(Table<Closure> all, Table<ClosureName> names) =>
        from one in all
        join name in names.Rows on new { one.In, one.Step } equals new { name.In, name.Step }
        select new Doing(one.In, one.Body, name.Let.Number, Task.Define, name.Let, 0);

    [Rule]
    static Facts<Reckoning> Ends(Table<Closure> all) =>
        from one in all
        from slot in one.In.Slots.Part(0, 3).Rows
        select new Reckoning(
            one.In, one.Body, Of(slot.Number), slot.Number == Here ? Reckoned.Here : Reckoned.Leaf, 0, Nowhere(), Nowhere(), slot.Number == 0 ? (Ref<Node>?)one.From : slot.Number == 1 ? (Ref<Node>?)one.To : null,
            Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    // Each end is stored as soon as it is known: in the first column the one that a fact goes from, in the other the one it goes to.
    [Rule]
    static Facts<Happens> Stores(Table<Closure> all) =>
        from one in all
        from slot in one.In.Slots.Part(0, 2).Rows
        select new Happens(
            one.In, one.Body, new Moment(Last, 0, slot.Number), Happening.Put, 0, new Label(Parameter.ApplyWrites, one.Body.Of, slot.Number + 1), Of(slot.Number), Of(Here), Marks.Kernel(), null, null,
            Nowhere());
}

/// <summary>Says the bodies that find the links of closures.</summary>
[Stage(
    Reads = [typeof(Closure), typeof(SideRows), typeof(SideStep), typeof(Partition), typeof(Slot), typeof(Node), typeof(Owner)],
    Rules = [typeof(ClosureNames), typeof(ClosureBodies)])]
public static class TellingClosures;

// Only where the repeat is divided so that there is a place for a closure is one found: inside a flow on a card, before the loop of its rounds
// on a processor. A repeat that is divided another way makes its facts as all others do.

/// <summary>A step whose repeat has its closure found.</summary>
[Fact(Combine.Any)] public readonly partial record struct FindsClosure(Ref<Partition> In, int Step);

static class ClosurePlaces
{
    [Rule]
    static Facts<FindsClosure> InFlows(Table<Closure> all, Table<FlowRepeat> flows) =>
        from one in all.Rows
        where one.At == ClosureAt.InFlow
        join flow in flows on new { one.In, one.Step } equals new { flow.In, flow.Step }
        select new FindsClosure(one.In, one.Step);

    [Rule]
    static Facts<FindsClosure> BeforeLoops(Table<Closure> all, Table<RoundRepeat> rounds) =>
        from one in all.Rows
        where one.At == ClosureAt.BeforeLoop
        join repeat in rounds.Rows on new { one.In, one.Step } equals new { repeat.In, repeat.Step }
        select new FindsClosure(one.In, one.Step);
}

/// <summary>Says which closures are found.</summary>
[Stage(Reads = [typeof(Closure), typeof(FlowRepeat), typeof(RoundRepeat), typeof(Partition)], Rules = [typeof(ClosurePlaces)])]
public static class PlacingClosures;

// The commands of a closure. An apply finds the links, just before the loop of the repeat. On the CPU a command then finds the closure, before
// the loop; on a graphics card the kernel of the flow does, which is told the same of it: which column of a fact is kept and which is moved,
// the columns of what waits for nothing, the rows that have the links with the two columns of their ends, whether the two are signed numbers,
// and what is made of what is found: a count, and two columns.

static class ClosureCommands
{
    const int Listed = 12;

    static Label Candidate(Ref<GrownFact> fact, int column) => new(Parameter.ConcatTo, Repeating.CandidatesAt(fact.Number), Labels.PartOf(column, 0));

    static Time ApplyAt(Ref<Closure> one) => new(one.Step, one.Body.Of, 0);

    static Time CloseAt(Ref<Closure> one) => new(one.Step, Times.AfterNodes(3, one.Step, 15), 0);

    static Label Ends(Ref<Closure> one, int column) => new(Parameter.ApplyWrites, one.Body.Of, column);

    static Handed At(Ref<Closure> one, Ref<GrownFact> fact, Ref<Node> from, int place) => place switch
    {
        1 => Hand.Number(one.Kept),
        2 => Hand.Number(1 - one.Kept),
        3 => Hand.Column(Candidate(fact, one.Kept)),
        4 => Hand.Column(Candidate(fact, 1 - one.Kept)),
        5 => Hand.Count(Labels.RowsOf(from)),
        6 => Hand.Column(Ends(one, 1)),
        7 => Hand.Column(Ends(one, 2)),
        8 => Hand.Number(one.IsKeptSigned ? 1 : 0),
        9 => Hand.Number(one.IsMovedSigned ? 1 : 0),
        10 => Hand.NewCount(),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    static Handed Applying(Ref<Closure> one, Ref<Node> from, int slot) => slot switch
    {
        0 => Hand.Kernel(KernelForm.Each, one.Body),
        1 => Hand.Count(Labels.RowsOf(from)),
        2 => Hand.Number(1),
        3 => Hand.ColumnsRead(),
        4 => Hand.CountsRead(),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    [Rule]
    static Facts<Command> Applies(Table<Closure> all, Table<FindsClosure> found) =>
        from one in all.Rows
        join finds in found on new { one.In, one.Step } equals new { finds.In, finds.Step }
        select new Command(one.In, ApplyAt(one), CommandKind.Apply, null);

    [Rule]
    static Facts<Argument> ApplyArguments(Table<Closure> all, Table<FindsClosure> found, Table<SideRows> sides) =>
        from one in all.Rows
        join finds in found on new { one.In, one.Step } equals new { finds.In, finds.Step }
        join side in sides.Rows on new { User = one.Join, Number = one.Side } equals new { side.User, side.Number }
        from slot in one.In.Slots.Part(0, 7).Rows
        select new Argument(
            one.In, ApplyAt(one), slot.Number < 5 ? Parameter.ApplyKernel + slot.Number : Parameter.ApplyWrites, 0, 0, slot.Number < 5 ? 0 : slot.Number - 4, Applying(one, side.From, slot.Number), null);

    [Rule]
    static Facts<Command> Closes(Table<Closure> all, Table<FindsClosure> found) =>
        from one in all.Rows
        where one.At == ClosureAt.BeforeLoop
        join finds in found on new { one.In, one.Step } equals new { finds.In, finds.Step }
        select new Command(one.In, CloseAt(one), CommandKind.Close, null);

    [Rule]
    static Facts<Argument> CloseRows(Table<Closure> all, Table<FindsClosure> found, Table<RepeatStep> repeats) =>
        from one in all.Rows
        join finds in found on new { one.In, one.Step } equals new { finds.In, finds.Step }
        where one.At == ClosureAt.BeforeLoop
        join repeat in repeats.Rows on new { one.In, one.Step } equals new { repeat.In, repeat.Step }
        from fact in repeat.Grows.At(0)
        select new Argument(
            one.In, CloseAt(one), Parameter.CloseBeforeRows, 0, 0, 0, Hand.Count(new Label(Parameter.ConcatTotal, Repeating.CandidatesAt(fact.Number), 0)), null);

    [Rule]
    static Facts<Argument> CloseTold(Table<Closure> all, Table<FindsClosure> found, Table<RepeatStep> repeats, Table<SideRows> sides) =>
        from one in all.Rows
        join finds in found on new { one.In, one.Step } equals new { finds.In, finds.Step }
        where one.At == ClosureAt.BeforeLoop
        join repeat in repeats.Rows on new { one.In, one.Step } equals new { repeat.In, repeat.Step }
        from fact in repeat.Grows.At(0)
        join side in sides.Rows on new { User = one.Join, Number = one.Side } equals new { side.User, side.Number }
        from slot in one.In.Slots.Part(1, Listed).Rows
        select new Argument(one.In, CloseAt(one), Parameter.CloseClosure, 0, 0, slot.Number, At(one, fact, side.From, slot.Number), null);

    [Rule]
    static Facts<Argument> FlowTold(Table<Closure> all, Table<FindsClosure> found, Table<RepeatStep> repeats, Table<SideRows> sides) =>
        from one in all.Rows
        join finds in found on new { one.In, one.Step } equals new { finds.In, finds.Step }
        where one.At == ClosureAt.InFlow
        join repeat in repeats.Rows on new { one.In, one.Step } equals new { repeat.In, repeat.Step }
        from fact in repeat.Grows.At(0)
        join side in sides.Rows on new { User = one.Join, Number = one.Side } equals new { side.User, side.Number }
        from slot in one.In.Slots.Part(1, Listed).Rows
        select new Argument(
            one.In, new Time(one.Step, Repeating.Loop(one.Step), 0), one.In.Target == Target.Cuda ? Parameter.FlowClosure : Parameter.AdvanceClosure, 0, 0, slot.Number,
            At(one, fact, side.From, slot.Number), null);
}

/// <summary>Says the commands of closures.</summary>
[Stage(
    Reads = [typeof(Closure), typeof(FindsClosure), typeof(RepeatStep), typeof(SideRows), typeof(GrownFact), typeof(Node), typeof(Partition), typeof(Slot), typeof(Declared)],
    Rules = [typeof(ClosureCommands)])]
public static class GivingClosures;
