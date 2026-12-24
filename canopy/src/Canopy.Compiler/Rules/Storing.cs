using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Relations whose rows are stored before anything goes over them: those that are put in an order, those of a group, and routes that something
// else needs one row after another. Every back end does this in the same way, so most of it is said once for all of them.

/// <summary>A command that every back end has for a node.</summary>
/// <param name="Number">Which of the commands of the node it is.</param>
[Fact(Combine.Any)] public readonly partial record struct Always(Ref<Node> Of, int Number, CommandKind Do);

/// <summary>What such a command is given, as for <see cref="Argument"/>.</summary>
[Fact(Combine.Any)] public readonly partial record struct AlwaysGiven(Ref<Node> Of, int Number, Parameter As, int Place, Handed Value);

/// <summary>A kernel that every back end has for a node. It goes over rows as they are, and stores something for each.</summary>
/// <param name="Over">Those rows.</param>
/// <param name="For">What it stores something of.</param>
[Fact(Combine.Any)] public readonly partial record struct Computes(Ref<Node> Of, int Number, Label Rows, Ref<Node> Over, Purpose Makes, Ref<Node> For);

/// <summary>That what goes by one name is what another one names, on every back end.</summary>
[Fact(Combine.Any)] public readonly partial record struct NamedAs(Label Name, Label Is);

/// <summary>Where the columns of a variable of some rows are: from a label on.</summary>
[Fact(Combine.Any)] public readonly partial record struct HandsOn(Ref<Node> Relation, Ref<Node> Variable, Label First);

/// <summary>A variable that a command Take gives rows that an index names.</summary>
/// <param name="From">The label of the first of its columns so far.</param>
[Fact(Combine.Any)] public readonly partial record struct Taking(Ref<Node> Of, int Number, Label Index, Label Rows, Ref<Node> Variable, Label From);

/// <summary>That the rows of a route are stored.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsStored(Ref<Node> Relation);

/// <summary>A variable that is stored with rows for that, or if they are those of another relation with other names, a name among these.</summary>
[Fact(Combine.Union)] public readonly partial record struct Stores(Ref<Node> Relation, Ref<Node> Variable);

/// <summary>That there is something to store for the names of a relation that is <see cref="IsPlain"/>.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsNaming(Ref<Node> Relation);

/// <summary>Something by which rows are put in an order, or into groups, or of which a total is the best: a key of the node.</summary>
[Fact(Combine.Any)] public readonly partial record struct OrderKey(Ref<Node> By, int Place, Ref<Node> Value, bool IsDescending);

/// <summary>How many of the first keys of an order can matter.</summary>
[Fact(Combine.Min)] public readonly partial record struct KeysThatMatter(Ref<Node> By, int Count);

[Fact(Combine.Sum)] public readonly partial record struct WordsOfOrder(Ref<Node> By, long Number);

/// <summary>An expression whose value is wanted for all rows of a relation, as columns.</summary>
/// <param name="Number">The number of the command that computes it, if one must.</param>
[Fact(Combine.Any)] public readonly partial record struct Wanted(Ref<Node> Of, int Number, Ref<Node> Over, Ref<Node> Value);

/// <summary>How something is kept, and what its first column is called.</summary>
public readonly record struct Columns(Located As, Label First);

/// <summary>The columns that it has already, or for a row that it is the number of the row.</summary>
[Fact(Combine.Only)] public readonly partial record struct ReadyAt(Ref<Wanted> Wanted, Columns Is);

/// <summary>That a name is one for something that has columns.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsRenaming(Ref<Node> Let);

/// <summary>That a column of a table is stored in fewer than 32 bits.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSmallColumn(Ref<Field> Column);

/// <summary>A total of a group that is needed.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeededTotal(Ref<Node> Group, int Place, Ref<Node> Total);

[Fact(Combine.Any)] public readonly partial record struct HasTotals(Ref<Node> Group);

[Stage(Reads = [
    typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(TypeColumn), typeof(TableColumn), typeof(Slot), typeof(Digits),
    typeof(RouteOf), typeof(RouteFrom), typeof(LastOver), typeof(LeavesOut), typeof(Has), typeof(NeededAfter), typeof(UsesVariable), typeof(IsPlain), typeof(InputRows), typeof(IsMerging), typeof(IsSorted), typeof(RisesAlong), typeof(Keeps), typeof(Seek), typeof(IsKnownBefore), typeof(IsInForeign), typeof(IsStored)])]
public static class Arranging
{
    // The numbers of the commands for one node.

    const int WordsBy = 0, SortedBy = 1, TakenBy = 2, AmountsBy = 3, TotalledBy = 4;
    const int DividedBy = 2, PickedBy = 3;
    const int StartedBy = 0, ReadBy = 11;
    internal const int KeptBy = 10;
    const int KeysFrom = 32, TotalsFrom = 128;

    static Label At(Parameter parameter, Ref<Node> node, int number, int part) => new(parameter, Times.Of(node.Number, number), part);

    static bool IsPutInOrder(NodeKind kind) => kind is NodeKind.Number or NodeKind.RunningTotal or NodeKind.WriteBytes;

    // Rows that are stored.

    /// <summary>Whether something goes over the rows of a relation itself, and not over what these are made of.</summary>
    static bool IsAlone(Ref<Node> node) => !node.Owner.IsMerging && Shaping.IsStep(node.Kind);

    static bool IsForOrder(Ref<Node> node) => (IsPutInOrder(node.Kind) || node.IsSorted) && node.InputRows is not null;

    [Rule]
    static Facts<IsStored> ForOrder(Table<Node> nodes) =>
        from node in nodes.Rows where IsForOrder(node) from input in node.InputRows where Shaping.IsStep(input.Kind) && !input.IsPlain select new IsStored(input);

    // The rows of the last step are given to the output at once.
    [Rule]
    static Facts<IsStored> OfEachStep(Table<Inside> parts) =>
        from part in parts.Rows
        where !part.Of.Owner.IsMerging && Shaping.IsRelation(part.Of.Kind) && Shaping.IsStep(part.Part.Kind) && !part.Part.IsPlain
        select new IsStored(part.Part);

    // What a repeat needs and does not depend on it is computed once.
    [Rule]
    static Facts<IsStored> BeforeRepeats(Table<IsKnownBefore> all) => from one in all where Shaping.IsStep(one.Relation.Kind) && !one.Relation.IsInForeign select new IsStored(one.Relation);

    // The rows that a step looks for must be there one by one.
    [Rule] static Facts<IsStored> ForSteps(Table<Seek> sides) => from side in sides where side.Relation.LastOver is not null select new IsStored(side.Relation);

    [Rule]
    static Facts<Stores> OfRoutes(Table<IsStored> stored) => from one in stored from variable in one.Relation.Has where one.Relation.NeededAfter.Contains(variable) select new Stores(one.Relation, variable);

    // Names alone go over the rows that they are given.

    [Rule]
    static Facts<Stores> OfNames(Table<Node> nodes) =>
        from node in nodes.Rows
        where IsForOrder(node) || IsAlone(node)
        from input in IsAlone(node) ? node.First : node.InputRows
        where input.Kind == NodeKind.Let && input.IsPlain
        from step in input.RouteOf
        where !step.IsRenaming
        from variable in step.Second
        where input.NeededAfter.Contains(variable)
        select new Stores(input, variable);

    [Rule] static Facts<IsNaming> Naming(Table<Stores> stored) => from one in stored where one.Relation.IsPlain select new IsNaming(one.Relation);

    [Rule] static Facts<NamedAs> RowsOfNames(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let && node.IsPlain from first in node.RouteFrom select new NamedAs(Labels.RowsOf(node), Labels.RowsOf(first));

    [Rule]
    static Facts<HandsOn> PastNames(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Let && node.IsPlain
        from first in node.RouteFrom
        from variable in first.Has
        where node.NeededAfter.Contains(variable)
        select new HandsOn(node, variable, Labels.VariableOf(first, variable));

    [Rule]
    static Facts<HandsOn> Renamed(Table<Node> nodes, Table<Wanted> wanted) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Let && node.IsPlain
        from step in node.RouteOf
        where step.IsRenaming
        join want in wanted.Rows on step equals want.Of
        from ready in want.ReadyAt
        from variable in step.Second
        select new HandsOn(node, variable, ready.First);

    // Values that have columns.

    [Rule] static Facts<IsSmallColumn> Small(Table<TableColumn> columns) =>
        from column in columns.Rows where column.As is Stored.Small or Stored.Text from field in column.Table.Columns.Part(column.Column, 1).Rows select new IsSmallColumn(field);

    [Rule]
    static Facts<Wanted> ByNames(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Let && node.IsPlain from value in node.Third from first in node.RouteFrom select new Wanted(node, 0, first, value);

    [Rule]
    static Facts<Wanted> ByKeys(Table<Inside> keys, Table<Inside> variables) =>
        from key in keys.Rows
        where key.Role == 2 && key.Of.IsSorted
        join variable in variables.Rows on new { key.Of, Role = 1, key.Place } equals new { variable.Of, variable.Role, variable.Place }
        where key.Of.NeededAfter.Contains(variable.Part)
        from input in key.Of.First
        select new Wanted(key.Of, KeysFrom + 2 * key.Place, input, key.Part);

    static bool IsBest(Ref<Node> total) => (Combining)total.Operator is Combining.Min or Combining.Max;

    [Rule]
    static Facts<Wanted> ByTotalsOf(Table<NeededTotal> totals) =>
        from one in totals
        where one.Group.IsSorted && IsBest(one.Total)
        from input in one.Group.First
        from value in one.Total.Second
        select new Wanted(one.Group, TotalsFrom + 4 * one.Place + 2, input, value);

    [Rule]
    static Facts<ReadyAt> OfVariables(Table<Wanted> wanted, Table<Keeps> kept) =>
        from want in wanted.Rows
        where want.Value.Kind == NodeKind.Local
        join one in kept on new { Relation = want.Over, Variable = want.Value } equals new { one.Relation, one.Variable }
        select new ReadyAt(want, new Columns(one.As, Labels.VariableOf(want.Over, want.Value)));

    [Rule]
    static Facts<ReadyAt> OfColumns(Table<Wanted> wanted, Table<Keeps> kept) =>
        from want in wanted.Rows
        where want.Value.Kind == NodeKind.ColumnOf
        from row in want.Value.First
        join one in kept on new { Relation = want.Over, Variable = row } equals new { one.Relation, one.Variable }
        where one.As == Located.Row
        from table in want.Value.Declared
        from field in table.Columns.Rows
        where field.Name == want.Value.Name && !field.IsSmallColumn
        select new ReadyAt(want, new Columns(Located.Columns, new Label(Parameter.TableColumn, table.Number, Labels.PartOf(table.Columns.IndexOf(field) ?? 0, 0))));

    [Rule] static Facts<IsRenaming> Renaming(Table<ReadyAt> ready) => from one in ready where one.Wanted.Of.Kind == NodeKind.Let && one.Is.As == Located.Columns select new IsRenaming(one.Wanted.Of);

    [Rule]
    static Facts<Computes> Values(Table<Wanted> wanted) =>
        from want in wanted.Rows where want.Of.Kind != NodeKind.Let && want.ReadyAt is null select new Computes(want.Of, want.Number, Labels.RowsOf(want.Over), want.Over, Purpose.Value, want.Value);

    /// <summary>The label of the first column of a value.</summary>
    static Label FirstOf(Ref<Wanted> want) => want.ReadyAt is { } ready ? ready.First : At(Parameter.ApplyWrites, want.Of, want.Number, Labels.PartOf(0, 0));

    static bool IsRow(Ref<Wanted> want) => want.ReadyAt is { } ready && ready.As == Located.Row;

    // Orders. The words of the keys are stored, and sorting them gives an index of the rows.

    // Sorting is stable. So a key that no two rows share ends an order, and if it rises with the rows that are sorted it says nothing that
    // their order does not. The first key is kept all the same, so that there is something to sort by.
    [Rule]
    static Facts<KeysThatMatter> EndedByRows(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.SortKey && IsPutInOrder(part.Of.Kind)
        from input in part.Of.InputRows
        from value in part.Part.First
        where input.RisesAlong.Contains(value)
        select new KeysThatMatter(part.Of, part.Place == 0 || part.Part.Operator == 1 ? part.Place + 1 : part.Place);

    [Rule]
    static Facts<OrderKey> OfOrders(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.SortKey && IsPutInOrder(part.Of.Kind) && part.Of.InputRows is not null && part.Place < (part.Of.KeysThatMatter ?? 1000000)
        from value in part.Part.First
        select new OrderKey(part.Of, part.Place, value, part.Part.Operator == 1);

    [Rule] static Facts<OrderKey> OfGroups(Table<Inside> parts) => from part in parts.Rows where part.Role == 2 && part.Of.IsSorted select new OrderKey(part.Of, part.Place, part.Part, false);

    [Rule] static Facts<OrderKey> OfTotals(Table<NeededTotal> totals) => from one in totals where one.Group.IsSorted && IsBest(one.Total) from value in one.Total.Second select new OrderKey(one.Total, 0, value, false);

    [Rule]
    static Facts<WordsOfOrder> Words(Table<OrderKey> keys, Table<TypeColumn> columns) =>
        from key in keys from type in key.Value.Type join column in columns.Rows on type equals column.Type select new WordsOfOrder(key.By, column.As == Stored.Wide ? 2 : 1);

    static int WordsOf(Ref<Node> by) => (int)by.WordsOfOrder;

    [Rule]
    static Facts<Computes> StoreWords(Table<Node> nodes) =>
        from node in nodes.Rows where IsForOrder(node) && WordsOf(node) > 0 from input in node.InputRows select new Computes(node, WordsBy, Labels.RowsOf(input), input, Purpose.Words, node);

    [Rule] static Facts<Always> Sorts(Table<Node> nodes) => from node in nodes.Rows where IsForOrder(node) select new Always(node, SortedBy, CommandKind.Sort);

    [Rule]
    static Facts<AlwaysGiven> SortsWords(Table<Node> nodes, Table<Digits> all) =>
        from node in nodes.Rows
        where IsForOrder(node)
        join digits in all.Rows on 0 equals digits.Number
        from slot in digits.Slots.Part(1, WordsOf(node)).Rows
        select new AlwaysGiven(node, SortedBy, Parameter.SortWords, slot.Number, Hand.Column(At(Parameter.ApplyWrites, node, WordsBy, slot.Number)));

    [Rule]
    static Facts<AlwaysGiven> SortsRows(Table<Node> nodes) =>
        from node in nodes.Rows where IsForOrder(node) from input in node.InputRows select new AlwaysGiven(node, SortedBy, Parameter.SortRows, 0, Hand.Count(Labels.RowsOf(input)));

    [Rule] static Facts<AlwaysGiven> SortsInto(Table<Node> nodes) => from node in nodes.Rows where IsForOrder(node) select new AlwaysGiven(node, SortedBy, Parameter.SortOrder, 0, Hand.NewColumn(Stored.Narrow));

    // Rows in an order.

    [Rule] static Facts<NamedAs> RowsInOrder(Table<Node> nodes) => from node in nodes.Rows where IsPutInOrder(node.Kind) from input in node.InputRows select new NamedAs(Labels.RowsOf(node), Labels.RowsOf(input));

    static bool IsCarried(Ref<Node> node, Ref<Node> variable) => node.NeededAfter.Contains(variable) || (node.Third is { } amount && node.Kind == NodeKind.RunningTotal && node.Second is { } value && value.UsesVariable.Contains(variable) && amount != variable);

    [Rule]
    static Facts<Taking> InOrder(Table<Node> nodes, Table<Keeps> kept) =>
        from node in nodes.Rows
        where IsPutInOrder(node.Kind)
        from input in node.InputRows
        join one in kept on input equals one.Relation
        where one.As != Located.Row && IsCarried(node, one.Variable)
        select new Taking(node, TakenBy, At(Parameter.SortOrder, node, SortedBy, 0), Labels.RowsOf(input), one.Variable, Labels.VariableOf(input, one.Variable));

    [Rule]
    static Facts<HandsOn> RowsAsOrder(Table<Node> nodes, Table<Keeps> kept) =>
        from node in nodes.Rows
        where IsPutInOrder(node.Kind)
        from input in node.InputRows
        join one in kept on input equals one.Relation
        where one.As == Located.Row && IsCarried(node, one.Variable)
        select new HandsOn(node, one.Variable, At(Parameter.SortOrder, node, SortedBy, 0));

    [Rule] static Facts<Computes> Amounts(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.RunningTotal select new Computes(node, AmountsBy, Labels.RowsOf(node), node, Purpose.Amount, node);

    [Rule] static Facts<Always> Totals(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.RunningTotal select new Always(node, TotalledBy, CommandKind.RunningTotal);

    static Handed ArgumentOfTotal(Ref<Node> node, int number) =>
        number == 0 ? Hand.Column(At(Parameter.ApplyWrites, node, AmountsBy, 1)) : number == 1 ? Hand.Count(Labels.RowsOf(node)) : Hand.NewColumn(Stored.Wide);

    [Rule]
    static Facts<AlwaysGiven> TotalsOf(Table<Node> nodes, Table<Digits> all) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.RunningTotal
        join digits in all.Rows on 0 equals digits.Number
        from slot in digits.Slots.Part(0, 3).Rows
        select new AlwaysGiven(node, TotalledBy, Parameter.RunningTotalAmount + slot.Number, 0, ArgumentOfTotal(node, slot.Number));

    [Rule]
    static Facts<HandsOn> Before(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.RunningTotal from variable in node.Third select new HandsOn(node, variable, At(Parameter.RunningTotalBefore, node, TotalledBy, 0));

    // Groups of sorted rows. The first row of each has its keys.

    [Rule] static Facts<Always> Divides(Table<IsSorted> groups) => from one in groups select new Always(one.Group, DividedBy, CommandKind.Divide);

    [Rule] static Facts<Always> Picks(Table<IsSorted> groups) => from one in groups select new Always(one.Group, PickedBy, CommandKind.Pick);

    [Rule] static Facts<NamedAs> RowsOfGroups(Table<IsSorted> groups) => from one in groups select new NamedAs(Labels.RowsOf(one.Group), At(Parameter.DivideGroups, one.Group, DividedBy, 0));

    [Rule]
    static Facts<AlwaysGiven> DividesWords(Table<IsSorted> groups, Table<Digits> all) =>
        from one in groups
        join digits in all.Rows on 0 equals digits.Number
        from slot in digits.Slots.Part(1, WordsOf(one.Group)).Rows
        select new AlwaysGiven(one.Group, DividedBy, Parameter.DivideWords, slot.Number, Hand.Column(At(Parameter.ApplyWrites, one.Group, WordsBy, slot.Number)));

    static Handed ArgumentOfDivide(Ref<Node> group, Ref<Node> input, int number) => number switch
    {
        1 => Hand.Column(At(Parameter.SortOrder, group, SortedBy, 0)),
        2 => Hand.Count(Labels.RowsOf(input)),
        3 => Hand.NewCount(),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    [Rule]
    static Facts<AlwaysGiven> DividesBy(Table<IsSorted> groups, Table<Digits> all) =>
        from one in groups
        from input in one.Group.First
        join digits in all.Rows on 0 equals digits.Number
        from slot in digits.Slots.Part(1, 4).Rows
        select new AlwaysGiven(one.Group, DividedBy, Parameter.DivideWords + slot.Number, 0, ArgumentOfDivide(one.Group, input, slot.Number));

    static Handed ArgumentOfPick(Ref<Node> group, int number) => number switch
    {
        0 => Hand.Column(At(Parameter.SortOrder, group, SortedBy, 0)),
        1 => Hand.Column(At(Parameter.DivideStart, group, DividedBy, 0)),
        2 => Hand.Count(At(Parameter.DivideGroups, group, DividedBy, 0)),
        3 => Hand.Flag(false),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    [Rule]
    static Facts<AlwaysGiven> PicksBy(Table<IsSorted> groups, Table<Digits> all) =>
        from one in groups
        join digits in all.Rows on 0 equals digits.Number
        from slot in digits.Slots.Part(0, 5).Rows
        select new AlwaysGiven(one.Group, PickedBy, Parameter.PickOrder + slot.Number, 0, ArgumentOfPick(one.Group, slot.Number));

    /// <summary>The number of the command that names the row that a value of a group is taken from.</summary>
    static Label RowFor(Ref<Wanted> want) => want.Number < TotalsFrom ? At(Parameter.PickRow, want.Of, PickedBy, 0) : At(Parameter.PickBestRow, want.Of, want.Number - 1, 0);

    // The variable of a key has its place, and that of a total too.
    [Rule]
    static Facts<Taking> KeysTaken(Table<Wanted> wanted, Table<Inside> variables) =>
        from want in wanted.Rows
        where want.Of.Kind == NodeKind.Group && want.Number < TotalsFrom && !IsRow(want)
        join variable in variables.Rows on new { want.Of, Role = 1, Place = (want.Number - KeysFrom) / 2 } equals new { variable.Of, variable.Role, variable.Place }
        select new Taking(want.Of, want.Number + 1, RowFor(want), Labels.RowsOf(want.Of), variable.Part, FirstOf(want));

    [Rule]
    static Facts<HandsOn> KeysAsRows(Table<Wanted> wanted, Table<Inside> variables) =>
        from want in wanted.Rows
        where want.Of.Kind == NodeKind.Group && want.Number < TotalsFrom && IsRow(want)
        join variable in variables.Rows on new { want.Of, Role = 1, Place = (want.Number - KeysFrom) / 2 } equals new { variable.Of, variable.Role, variable.Place }
        select new HandsOn(want.Of, variable.Part, RowFor(want));

    // Totals of groups.

    [Rule]
    static Facts<NeededTotal> Needed(Table<Inside> parts) =>
        from part in parts.Rows where part.Part.Kind == NodeKind.Total from result in part.Part.First where part.Of.NeededAfter.Contains(result) select new NeededTotal(part.Of, part.Place, part.Part);

    [Rule] static Facts<HasTotals> WithTotals(Table<NeededTotal> totals) => from one in totals select new HasTotals(one.Group);

    [Rule]
    static Facts<Computes> StoreAmounts(Table<NeededTotal> totals) =>
        from one in totals
        where one.Group.IsSorted
        from input in one.Group.First
        select new Computes(one.Group, TotalsFrom + 4 * one.Place, Labels.RowsOf(input), input, IsBest(one.Total) ? Purpose.Words : Purpose.Amount, one.Total);

    [Rule]
    static Facts<Always> TotalsBy(Table<NeededTotal> totals) =>
        from one in totals where one.Group.IsSorted select new Always(one.Group, TotalsFrom + 4 * one.Place + 1, IsBest(one.Total) ? CommandKind.PickBest : CommandKind.GroupTotal);

    static Handed ArgumentOfBest(Ref<Node> group, Ref<Node> input, bool isLargest, int number) => number switch
    {
        1 => Hand.Column(At(Parameter.SortOrder, group, SortedBy, 0)),
        2 => Hand.Count(Labels.RowsOf(input)),
        3 => Hand.Column(At(Parameter.DivideStart, group, DividedBy, 0)),
        4 => Hand.Count(At(Parameter.DivideGroups, group, DividedBy, 0)),
        5 => isLargest ? Hand.Flag(true) : Hand.Flag(false),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    static Handed ArgumentOfGroup(Ref<Node> group, Ref<Node> input, int total, int number) => number switch
    {
        0 => Hand.Column(At(Parameter.ApplyWrites, group, TotalsFrom + 4 * total, 1)),
        1 => Hand.Column(At(Parameter.SortOrder, group, SortedBy, 0)),
        2 => Hand.Count(Labels.RowsOf(input)),
        3 => Hand.Column(At(Parameter.DivideStart, group, DividedBy, 0)),
        4 => Hand.Count(At(Parameter.DivideGroups, group, DividedBy, 0)),
        5 => Hand.NewColumn(Stored.Wide),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<AlwaysGiven> BestOf(Table<NeededTotal> totals, Table<Digits> all) =>
        from one in totals
        where one.Group.IsSorted && IsBest(one.Total)
        from input in one.Group.First
        join digits in all.Rows on 0 equals digits.Number
        from slot in digits.Slots.Part(1, 6).Rows
        select new AlwaysGiven(
            one.Group, TotalsFrom + 4 * one.Place + 1, Parameter.PickBestWords + slot.Number, 0, ArgumentOfBest(one.Group, input, (Combining)one.Total.Operator == Combining.Max, slot.Number));

    [Rule]
    static Facts<AlwaysGiven> BestWords(Table<NeededTotal> totals, Table<Digits> all) =>
        from one in totals
        where one.Group.IsSorted && IsBest(one.Total)
        join digits in all.Rows on 0 equals digits.Number
        from slot in digits.Slots.Part(1, WordsOf(one.Total)).Rows
        select new AlwaysGiven(
            one.Group, TotalsFrom + 4 * one.Place + 1, Parameter.PickBestWords, slot.Number, Hand.Column(At(Parameter.ApplyWrites, one.Group, TotalsFrom + 4 * one.Place, slot.Number)));

    [Rule]
    static Facts<AlwaysGiven> SumOf(Table<NeededTotal> totals, Table<Digits> all) =>
        from one in totals
        where one.Group.IsSorted && !IsBest(one.Total)
        from input in one.Group.First
        join digits in all.Rows on 0 equals digits.Number
        from slot in digits.Slots.Part(0, 6).Rows
        select new AlwaysGiven(one.Group, TotalsFrom + 4 * one.Place + 1, Parameter.GroupTotalValue + slot.Number, 0, ArgumentOfGroup(one.Group, input, one.Place, slot.Number));

    [Rule]
    static Facts<HandsOn> SumsAsColumns(Table<NeededTotal> totals) =>
        from one in totals
        where one.Group.IsSorted && !IsBest(one.Total)
        from result in one.Total.First
        select new HandsOn(one.Group, result, At(Parameter.GroupTotalTotal, one.Group, TotalsFrom + 4 * one.Place + 1, 0));

    [Rule]
    static Facts<Taking> BestTaken(Table<Wanted> wanted, Table<NeededTotal> totals) =>
        from want in wanted.Rows
        where want.Number >= TotalsFrom && !IsRow(want)
        join one in totals on new { Group = want.Of, Place = (want.Number - TotalsFrom) / 4 } equals new { one.Group, one.Place }
        from result in one.Total.First
        select new Taking(want.Of, want.Number + 1, RowFor(want), Labels.RowsOf(want.Of), result, FirstOf(want));

    [Rule]
    static Facts<HandsOn> BestAsRows(Table<Wanted> wanted, Table<NeededTotal> totals) =>
        from want in wanted.Rows
        where want.Number >= TotalsFrom && IsRow(want)
        join one in totals on new { Group = want.Of, Place = (want.Number - TotalsFrom) / 4 } equals new { one.Group, one.Place }
        from result in one.Total.First
        select new HandsOn(want.Of, result, RowFor(want));

    // Groups whose rows have places. What makes these is a kernel, what gives them something is a route, and what is there is kept.

    static bool IsPlaced(Ref<Node> node) => node.Kind == NodeKind.Group && !node.IsSorted;

    /// <summary>The rows that a group could be about.</summary>
    [Rule]
    static Facts<Computes> Starts(Table<PlacedGroup> keys) => from key in keys select new Computes(key.Group, StartedBy, key.Rows, key.Group, Purpose.Start, key.Group);

    [Rule]
    static Facts<PlacedGroup> PlacesOf(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Role == 2 && IsPlaced(part.Of)
        from type in part.Part.Type
        from table in type.Declared
        select new PlacedGroup(part.Of, new Label(Parameter.TableRows, table.Number, 0));

    [Rule] static Facts<Always> Keeping(Table<PlacedGroup> keys) => from key in keys select new Always(key.Group, KeptBy, CommandKind.Keep);

    [Rule]
    static Facts<AlwaysGiven> KeepsWhat(Table<PlacedGroup> keys, Table<Digits> all) =>
        from key in keys
        join digits in all.Rows on 0 equals digits.Number
        from slot in digits.Slots.Part(0, 4).Rows
        select new AlwaysGiven(
            key.Group, KeptBy, Parameter.KeepFlags + slot.Number, 0,
            slot.Number == 0 ? Hand.Column(At(Parameter.ApplyWrites, key.Group, StartedBy, 1)) : slot.Number == 1 ? Hand.Count(key.Rows) : slot.Number == 2 ? Hand.NewCount() : Hand.NewColumn(Stored.Narrow));

    [Rule] static Facts<NamedAs> RowsKept(Table<PlacedGroup> keys) => from key in keys select new NamedAs(Labels.RowsOf(key.Group), At(Parameter.KeepKept, key.Group, KeptBy, 0));

    [Rule]
    static Facts<HandsOn> PlacesAsKeys(Table<Inside> parts) => from part in parts.Rows where part.Role == 1 && IsPlaced(part.Of) select new HandsOn(part.Of, part.Part, At(Parameter.KeepIndex, part.Of, KeptBy, 0));

    [Rule]
    static Facts<Computes> Reads(Table<PlacedGroup> keys) =>
        from key in keys where key.Group.HasTotals select new Computes(key.Group, ReadBy, At(Parameter.KeepKept, key.Group, KeptBy, 0), key.Group, Purpose.Totals, key.Group);

    [Rule]
    static Facts<HandsOn> ReadAsTotals(Table<NeededTotal> totals) =>
        from one in totals where IsPlaced(one.Group) from result in one.Total.First select new HandsOn(one.Group, result, At(Parameter.ApplyWrites, one.Group, ReadBy, Labels.PartOf(one.Place, 0)));

    // What is taken, and what it is called.

    [Rule] static Facts<Always> Takes(Table<Taking> all) => from one in all select new Always(one.Of, one.Number, CommandKind.Take);

    [Rule] static Facts<AlwaysGiven> TakesBy(Table<Taking> all) => from one in all select new AlwaysGiven(one.Of, one.Number, Parameter.TakeIndex, 0, Hand.Column(one.Index));

    [Rule] static Facts<AlwaysGiven> TakesRows(Table<Taking> all) => from one in all select new AlwaysGiven(one.Of, one.Number, Parameter.TakeRows, 0, Hand.Count(one.Rows));

    static Label Next(Label label, int leaf) => new(label.As, label.Of, label.Part + leaf);

    [Rule]
    static Facts<AlwaysGiven> TakesFrom(Table<Taking> all, Table<TypeColumn> columns) =>
        from one in all
        from type in one.Variable.Type
        join column in columns.Rows on type equals column.Type
        select new AlwaysGiven(one.Of, one.Number, Parameter.TakeFrom, Labels.PartOf(one.Variable.Operator, column.Leaf), Hand.Column(Next(one.From, column.Leaf)));

    [Rule]
    static Facts<AlwaysGiven> TakesTo(Table<Taking> all, Table<TypeColumn> columns) =>
        from one in all
        from type in one.Variable.Type
        join column in columns.Rows on type equals column.Type
        select new AlwaysGiven(one.Of, one.Number, Parameter.TakeTo, Labels.PartOf(one.Variable.Operator, column.Leaf), Hand.NewColumn(column.As));

    [Rule]
    static Facts<HandsOn> Taken(Table<Taking> all) => from one in all select new HandsOn(one.Of, one.Variable, At(Parameter.TakeTo, one.Of, one.Number, Labels.PartOf(one.Variable.Operator, 0)));

    [Rule]
    static Facts<NamedAs> Named(Table<HandsOn> all, Table<TypeColumn> columns) =>
        from one in all
        from type in one.Variable.Type
        join column in columns.Rows on type equals column.Type
        select new NamedAs(Next(Labels.VariableOf(one.Relation, one.Variable), column.Leaf), Next(one.First, column.Leaf));
}

/// <summary>A group whose rows have places, and how many of these there are.</summary>
[Fact(Combine.Any)] public readonly partial record struct PlacedGroup(Ref<Node> Group, Label Rows);
