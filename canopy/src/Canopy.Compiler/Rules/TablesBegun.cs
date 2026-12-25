using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// A step that looks rows up in a table goes over those of each value of its first key, which is the row of another table: where they begin, and
// how many there are. A set that is put in order has these from the start. Others, inputs above all, get them from the first step that looks.

/// <summary>A table that has, from whoever makes it, where the rows of each value of its first key begin.</summary>
[Fact(Combine.Union)] public readonly partial record struct HasRuns(Ref<Declared> Table, Ref<Partition> In);

/// <summary>The step that finds them for a table that does not: the first that looks rows up in it.</summary>
[Fact(Combine.Min)] public readonly partial record struct BegunAt(Ref<Partition> In, Ref<Declared> Table, int Step);

/// <summary>
/// Where that step first looks: the least of the sides that do, by the node that looks and the number of the side. It puts the tables of a step
/// in order, and gives their commands their times.
/// </summary>
[Fact(Combine.Min)] public readonly partial record struct BegunOrder(Ref<Partition> In, Ref<Declared> Table, int Order);

static class FirstSearches
{
    static int Order(Ref<SideRows> side) => 2 * side.User.Number + side.Number;

    [Rule]
    static Facts<BegunOrder> Ordered(Table<SideRows> sides, Table<DividedRule> rules, Table<BegunAt> begun) =>
        from side in sides.Rows
        where side.IsSearched
        from table in side.From.Declared
        join one in rules.Rows on side.Rule equals one.Rule
        join first in begun on new { one.In, Table = table, one.Step } equals new { first.In, first.Table, first.Step }
        select new BegunOrder(one.In, table, Order(side));

    [Rule]
    static Facts<BegunOrder> OrderedInRepeats(Table<SideRows> sides, Table<RepeatStep> repeats, Table<BegunAt> begun) =>
        from side in sides.Rows
        where side.IsSearched
        from table in side.From.Declared
        join repeat in repeats.Rows on side.Rule.In equals repeat.Rules
        join first in begun on new { repeat.In, Table = table, repeat.Step } equals new { first.In, first.Table, first.Step }
        select new BegunOrder(repeat.In, table, Order(side));

    [Rule]
    static Facts<HasRuns> Runs(Table<AlsoCalled> names, Table<Declared> tables) =>
        from one in names.Rows
        where one.Name.As == Parameter.TableFirst
        join table in tables.Rows on one.Name.Of equals table.Number
        select new HasRuns(table, one.In);

    [Rule]
    static Facts<BegunAt> Alone(Table<SideRows> sides, Table<DividedRule> rules) =>
        from side in sides.Rows
        where side.IsSearched
        from table in side.From.Declared
        join one in rules.Rows on side.Rule equals one.Rule
        where !table.HasRuns.Contains(one.In)
        select new BegunAt(one.In, table, one.Step);

    [Rule]
    static Facts<BegunAt> Repeated(Table<SideRows> sides, Table<RepeatStep> repeats) =>
        from side in sides.Rows
        where side.IsSearched
        from table in side.From.Declared
        join repeat in repeats.Rows on side.Rule.In equals repeat.Rules
        where !table.HasRuns.Contains(repeat.In)
        select new BegunAt(repeat.In, table, repeat.Step);
}

[Stage(
    Reads = [typeof(AlsoCalled), typeof(SideRows), typeof(DividedRule), typeof(RepeatStep), typeof(Node), typeof(Owner), typeof(Declared), typeof(Partition)],
    Rules = [typeof(FirstSearches)])]
public static class FindingBegun;

// Where the rows of each value of a first key begin is found in four commands: the rows are divided into groups by that key, an apply over the
// groups finds for each its value and how many rows it has, and two scatters put where it begins and how many there are at that value. They
// come before all else of their step.

static class BeginningRuns
{
    /// <summary>The time of one of the four commands of a table within its step, which is before the times of all others.</summary>
    internal static int At(int order, int command) => -(1 << 30) + 4 * order + command;

    internal static Label BodyOf(int order) => new(Parameter.ApplyKernel, At(order, 1), 0);

    // What the apply's body computes for a group.
    const int Here = 0, One = 1, Start = 2, After = 3, Next = 4, Row = 5, Size = 6;

    static Mark Of(int role) => new(Marks.OfTable, role);

    static Label Nowhere() => new(Parameter.RowNumber, 0, 0);

    static Label Starts(int order) => new(Parameter.DivideStart, At(order, 0), 0);

    static Label Key(Ref<Declared> table) => new(Parameter.TableColumn, table.Number, 1);

    static Label Written(int order, int column) => new(Parameter.ApplyWrites, At(order, 1), column);

    static Reckoned AsOf(int role) => role switch
    {
        Here => Reckoned.Here,
        One => Reckoned.Number,
        After or Size => Reckoned.Operation,
        _ => Reckoned.Column,
    };

    static int NumberOf(int role) => role switch { One => 1, After => (int)BinaryKind.Add, Size => (int)BinaryKind.Subtract, _ => 0 };

    static Label ColumnOf(int role, int order, Ref<Declared> table) => role switch { Start or Next => Starts(order), Row => Key(table), _ => Nowhere() };

    static Mark FirstOf(int role) => role switch
    {
        Start or After => Of(Here),
        Next => Of(After),
        Row => Of(Start),
        Size => Of(Next),
        _ => Marks.Kernel(),
    };

    static Mark SecondOf(int role) => role switch { After => Of(One), Size => Of(Start), _ => Marks.Kernel() };

    [Rule]
    static Facts<Reckoning> Values(Table<BegunOrder> all) =>
        from one in all
        from slot in one.In.Slots.Part(Here, Size + 1).Rows
        select new Reckoning(
            one.In, BodyOf(one.Order), Of(slot.Number), AsOf(slot.Number), NumberOf(slot.Number), ColumnOf(slot.Number, one.Order, one.Table), Nowhere(), null, FirstOf(slot.Number),
            SecondOf(slot.Number), Marks.Kernel());

    static Label TableRows(int number) => new(Parameter.TableRows, number, 0);

    // The rows of the table that the first key refers to.
    static Label KeyRows(Ref<Declared> table) => table.Columns.At(0) is { } key && key.Type.Declared is { } other ? TableRows(other.Number) : Labels.One();

    [Rule]
    static Facts<Command> Commands(Table<BegunOrder> all, Table<BegunAt> steps) =>
        from one in all
        join begun in steps on new { one.In, one.Table } equals new { begun.In, begun.Table }
        from slot in one.In.Slots.Part(0, 4).Rows
        select new Command(one.In, new Time(begun.Step, At(one.Order, slot.Number), 0), slot.Number switch { 0 => CommandKind.Divide, 1 => CommandKind.Apply, _ => CommandKind.Scatter }, null);

    static Handed Dividing(int slot, int order, Ref<Declared> table) => slot switch
    {
        0 => Hand.Column(Key(table)),
        1 => Hand.Column(Labels.RowNumber()),
        2 => Hand.Count(TableRows(table.Number)),
        3 => Hand.NewCount(),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    static Label Groups(int order) => new(Parameter.DivideGroups, At(order, 0), 0);

    static Handed Applying(int slot, int order) => slot switch
    {
        0 => Hand.Kernel(KernelForm.Each, BodyOf(order)),
        1 => Hand.Count(Groups(order)),
        2 => Hand.Number(1),
        3 => Hand.ColumnsRead(),
        4 => Hand.CountsRead(),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    // Where each group begins, or how many rows it has, is put at the value of its key.
    static Handed Scattering(int slot, int order, Ref<Declared> table, bool isCount) => slot switch
    {
        0 => Hand.Column(Written(order, 1)),
        1 => Hand.Column(isCount ? Written(order, 2) : Starts(order)),
        2 => Hand.Count(Groups(order)),
        3 => Hand.Count(KeyRows(table)),
        4 => Hand.NewColumn(Stored.Narrow),
        _ => Hand.Number(0),
    };

    [Rule]
    static Facts<Argument> Divides(Table<BegunOrder> all, Table<BegunAt> steps) =>
        from one in all
        join begun in steps on new { one.In, one.Table } equals new { begun.In, begun.Table }
        from slot in one.In.Slots.Part(0, 5).Rows
        select new Argument(
            one.In, new Time(begun.Step, At(one.Order, 0), 0), Parameter.DivideWords + slot.Number, 0, 0, slot.Number == 0 ? 1 : 0, Dividing(slot.Number, one.Order, one.Table), null);

    [Rule]
    static Facts<Argument> Applies(Table<BegunOrder> all, Table<BegunAt> steps) =>
        from one in all
        join begun in steps on new { one.In, one.Table } equals new { begun.In, begun.Table }
        from slot in one.In.Slots.Part(0, 7).Rows
        select new Argument(
            one.In, new Time(begun.Step, At(one.Order, 1), 0), slot.Number < 5 ? Parameter.ApplyKernel + slot.Number : Parameter.ApplyWrites, 0, 0, slot.Number < 5 ? 0 : slot.Number - 4,
            Applying(slot.Number, one.Order), null);

    [Rule]
    static Facts<Argument> Scatters(Table<BegunOrder> all, Table<BegunAt> steps) =>
        from one in all
        join begun in steps on new { one.In, one.Table } equals new { begun.In, begun.Table }
        from slot in one.In.Slots.Part(0, 12).Rows
        select new Argument(
            one.In, new Time(begun.Step, At(one.Order, 2 + slot.Number / 6), 0), Parameter.ScatterAt + slot.Number % 6, 0, 0, 0, Scattering(slot.Number % 6, one.Order, one.Table, slot.Number >= 6), null);

    [Rule]
    static Facts<AlsoCalled> Names(Table<BegunOrder> all) =>
        from one in all
        from slot in one.In.Slots.Part(0, 2).Rows
        select new AlsoCalled(
            one.In, new Label(slot.Number == 0 ? Parameter.TableFirst : Parameter.TableCount, one.Table.Number, 0), new Label(Parameter.ScatterResult, At(one.Order, 2 + slot.Number), 0));

    // The value of the group and then how many rows it has, each stored as soon as it is known.
    [Rule]
    static Facts<Happens> Stores(Table<BegunOrder> all) =>
        from one in all
        from slot in one.In.Slots.Part(0, 2).Rows
        select new Happens(
            one.In, BodyOf(one.Order), new Moment(0, 0, slot.Number), Happening.Put, 0, Written(one.Order, slot.Number + 1), Of(slot.Number == 0 ? Row : Size), Of(Here), Marks.Kernel(), null,
            null, Nowhere());
}

[Stage(Reads = [typeof(BegunOrder), typeof(BegunAt), typeof(Partition), typeof(Slot), typeof(Declared), typeof(Field), typeof(Typed)], Rules = [typeof(BeginningRuns)])]
public static class TellingBegun;
