using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Facts that spread along links which rules go along both ways, without a change. Then every row gets the best value that any row has, or that
// something is so of one, which it is linked to in any number of steps. So nothing has to spread: rows that are linked are put in one group,
// each group gets the best of its values, and each row that of its group. That takes about one look at each link, however long the ways are.

/// <summary>A repeat of the plan that is divided that way.</summary>
/// <param name="Links">The table whose rows are the links.</param>
/// <param name="There">The rule that hands the fact on along them. Another one hands it back.</param>
[Fact(Combine.Any)] public readonly partial record struct UnitedRepeat(Ref<Partition> In, int Step, Ref<Together> Rules, Ref<GrownFact> Fact, Ref<Declared> Links, Ref<Owner> There);

/// <summary>What the commands of such a repeat do, and the names of what they make. All are about its fact.</summary>
static class Unite
{
    // The two ends of each link, the groups, a place for what each group has, and what earlier rules give it.
    public const int From = 0, To = 1, Group = 2, Start = 3, Earlier = 4;

    // After the rules that are no links: the rows whose group has something, and what that is.
    public const int HasAny = 5, Rows = 6, Values = 7;

    public const int All = 8;

    public static int PlaceOf(int what, int fact) => what < HasAny ? Times.BeforeNodes(what, fact, 0) : Times.AfterNodes(what - HasAny, fact, 0);

    public static Label Column(int what, int fact, int part) => new(Parameter.ApplyWrites, PlaceOf(what, fact), part);

    public static Label GroupOf(int fact) => new(Parameter.CollapseGroup, PlaceOf(Group, fact), 0);

    public static Label CountOf(int fact) => new(Parameter.KeepKept, PlaceOf(Rows, fact), 0);

    public static Label IndexOf(int fact) => new(Parameter.KeepIndex, PlaceOf(Rows, fact), 0);
}

/// <summary>A command of such a repeat.</summary>
[Fact(Combine.Any)] public readonly partial record struct UniteCommand(Ref<UnitedRepeat> In, Time At, int What, CommandKind Do, Label Rows);

/// <summary>Has the rules divided that are no links: what they make goes to the places of groups.</summary>
[Stage(
    Reads = [
        typeof(UnitedRepeat), typeof(GrownFact), typeof(StillGrows), typeof(Partition), typeof(Node), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(byte),
        typeof(Slot), typeof(MadeEarlier)])]
public static class UnitingFirst
{
    [Rule]
    static Facts<Ending> OfOthers(Table<UnitedRepeat> repeats, Table<Owner> owners) =>
        from repeat in repeats.Rows
        join rule in owners.Rows on repeat.Rules equals rule.In
        where rule.Kind == OwnerKind.Rule && !rule.Root.StillGrows
        from output in rule.Root.Second
        from relation in rule.Root.First
        select new Ending(repeat.In, repeat.Step, 0, 0, Purpose.Places, output, relation);
}

[Stage(
    Reads = [
        typeof(UnitedRepeat), typeof(MadeEarlier), typeof(GrownFact), typeof(Partition), typeof(Node), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(byte),
        typeof(Slot), typeof(TableColumn), typeof(HasEarlier), typeof(FirstNode)])]
public static class Uniting
{
    static bool HasValue(Ref<UnitedRepeat> one) => one.Fact.Fact.Keys < one.Fact.Fact.Columns.Count;

    static CommandKind KindOf(Ref<UnitedRepeat> one, int what) => what switch
    {
        Unite.From or Unite.To or Unite.Start or Unite.HasAny => CommandKind.Apply,
        Unite.Group => CommandKind.Collapse,
        Unite.Earlier => one.Fact.HasEarlier ? CommandKind.Update : CommandKind.Unsupported,
        Unite.Rows => CommandKind.Keep,
        _ => HasValue(one) ? CommandKind.Apply : CommandKind.Unsupported,
    };

    static Label CountOf(Ref<Declared>? table) => table is { } known ? new(Parameter.TableRows, known.Number, 0) : Labels.Never();

    /// <summary>The rows that could have the fact.</summary>
    static Label RowsOf(Ref<UnitedRepeat> one) => CountOf(one.Fact.Fact.Columns.At(0) is { } key ? key.Type.Declared : null);

    [Rule]
    static Facts<UniteCommand> Steps(Table<UnitedRepeat> repeats) =>
        from one in repeats.Rows
        from slot in one.In.Slots.Part(0, Unite.All).Rows
        let kind = KindOf(one, slot.Number)
        where kind != CommandKind.Unsupported
        select new UniteCommand(
            one, new Time(one.Step, Unite.PlaceOf(slot.Number, one.Fact.Number), 0), slot.Number, kind,
            slot.Number is Unite.From or Unite.To ? CountOf(one.Links) : slot.Number == Unite.Values ? Unite.CountOf(one.Fact.Number) : RowsOf(one));

    [Rule] static Facts<Command> Commands(Table<UniteCommand> all) => from one in all.Rows select new Command(one.In.In, one.At, one.Do, null);

    static Handed ArgumentOf(Ref<UniteCommand> one, int number) => one.Do switch
    {
        CommandKind.Apply => number switch
        {
            0 => Hand.Kernel(one.What is Unite.From or Unite.To ? KernelForm.Some : KernelForm.Each, new Label(Parameter.ApplyKernel, one.At.At, 0)), 1 => Hand.Count(one.Rows), 2 => Hand.Number(1), 3 => Hand.ColumnsRead(), 4 => Hand.CountsRead(), _ => Hand.Nothing(),
        },
        CommandKind.Update => number switch
        {
            0 => Hand.Kernel(KernelForm.SharedChange, new Label(Parameter.ApplyKernel, one.At.At, 0)), 1 => Hand.Said(Giving.Earlier), 2 => Hand.ColumnsRead(), 3 => Hand.CountsRead(), _ => Hand.Nothing(),
        },
        CommandKind.Collapse => number switch
        {
            0 => Hand.Column(Unite.Column(Unite.From, one.In.Fact.Number, 1)), 1 => Hand.Column(Unite.Column(Unite.To, one.In.Fact.Number, 1)), 2 => Hand.Count(CountOf(one.In.Links)), 3 => Hand.Count(one.Rows),
            4 => Hand.NewColumn(Stored.Narrow), 5 => Hand.Flag(true), _ => Hand.Nothing(),
        },
        CommandKind.Keep => number switch
        {
            0 => Hand.Column(Unite.Column(Unite.HasAny, one.In.Fact.Number, 1)), 1 => Hand.Count(one.Rows), 2 => Hand.NewCount(), 3 => Hand.NewColumn(Stored.Narrow), _ => Hand.Nothing(),
        },
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<Argument> Single(Table<UniteCommand> all) =>
        from one in all.Rows
        from slot in one.In.In.Slots.Part(0, 6).Rows
        let value = ArgumentOf(one, slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(one.In.In, one.At, (Parameter)(32 * (int)one.Do) + slot.Number, 0, 0, 0, value, one.In.Fact.Fact);

    // Whether a group has anything, and the word of the best that it has.
    [Rule]
    static Facts<Argument> Written(Table<UniteCommand> all) =>
        from one in all.Rows
        where one.Do == CommandKind.Apply && one.What != Unite.Values
        from slot in one.In.In.Slots.Part(1, one.What == Unite.Start && HasValue(one.In) ? 2 : 1).Rows
        select new Argument(one.In.In, one.At, Parameter.ApplyWrites, 0, 0, slot.Number, Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Argument> ValuesGiven(Table<UniteCommand> all, Table<TableColumn> columns) =>
        from one in all.Rows
        where one.What == Unite.Values
        join column in columns.Rows on new { Table = one.In.Fact.Fact, Column = one.In.Fact.Fact.Keys } equals new { column.Table, column.Column }
        select new Argument(one.In.In, one.At, Parameter.ApplyWrites, 0, 0, column.Leaf + 1, Hand.NewColumn(column.As), null);

    [Rule] static Facts<ChangesPlaces> Changed(Table<UniteCommand> all) => from one in all.Rows where one.What == Unite.Earlier select new ChangesPlaces(one.In.In, one.At, Parameter.UpdateChanges, 0, one.In.Fact.Fact);

    [Rule]
    static Facts<AlsoCalled> Places(Table<UnitedRepeat> repeats) =>
        from one in repeats.Rows
        from slot in one.In.Slots.Part(0, HasValue(one) ? 2 : 1).Rows
        select new AlsoCalled(one.In, new Label(slot.Number == 0 ? Parameter.PlaceIsThere : Parameter.PlaceValue, one.Fact.Fact.Number, slot.Number), Unite.Column(Unite.Start, one.Fact.Number, slot.Number + 1));

    [Rule]
    static Facts<Doing> Bodies(Table<UniteCommand> all) =>
        from one in all.Rows
        where one.Do is CommandKind.Apply or CommandKind.Update
        from first in one.In.Rules.FirstNode
        select new Doing(one.In.In, new Label(Parameter.ApplyKernel, one.At.At, 0), 0, Task.Unite, first, one.What);

    [Rule]
    static Facts<MadeTable> Left(Table<UnitedRepeat> repeats) =>
        from one in repeats.Rows select new MadeTable(one.In, one.Step, one.Fact, Unite.CountOf(one.Fact.Number), new Label(Parameter.Left, one.Fact.Number, 0), true);

    [Rule]
    static Facts<AlsoCalled> LeftColumns(Table<UnitedRepeat> repeats, Table<TableColumn> columns) =>
        from one in repeats.Rows
        join column in columns.Rows on one.Fact.Fact equals column.Table
        select new AlsoCalled(
            one.In, new Label(Parameter.Left, one.Fact.Number, Labels.PartOf(column.Column, column.Leaf)),
            column.Column == 0 ? Unite.IndexOf(one.Fact.Number) : Unite.Column(Unite.Values, one.Fact.Number, column.Leaf + 1));
}
