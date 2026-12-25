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
