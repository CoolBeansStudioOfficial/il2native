using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What kernels of the general form do for a row. On the CPU one kernel goes along the rows and has what is carried in variables. On graphics
// cards a kernel says what a row does to what is carried, and once that is known for all rows before it, what the results of the row are.
// Both have parts: what is carried at first, and then a row. On cards a row has two, without and with what is carried to it.

/// <summary>Something that a solution carries, if it can be only one of a few values: how many, and by how much its number is multiplied in that of all of them together.</summary>

/// <summary>The kernel that goes along the rows on the CPU, or the one that only finds what is carried on.</summary>
[Fact(Combine.Any)] public readonly partial record struct AlongBody(Ref<GoingAlong> Of, bool IsMeasure, Label Body);

/// <summary>The kernel that writes which class each row is of, for a table that is for classes.</summary>
[Fact(Combine.Any)] public readonly partial record struct ClassBody(Ref<GoingAlong> Of, Label Body);

/// <summary>A kernel of a solution on a graphics card.</summary>
[Fact(Combine.Any)] public readonly partial record struct FoldBody(Ref<FoldCommand> Of, Label Body);

/// <summary>One of the parts of a body that is about a row.</summary>
/// <param name="IsCarryingRow">Whether anything is carried in it: not in a kernel that only takes results to places.</param>
/// <param name="Knows">Whether what is carried to the row is known in it, or there is nothing.</param>
[Fact(Combine.Any)] public readonly partial record struct RowPart(Ref<Partition> In, Label Body, int Part, bool IsAlong, bool IsMeasure, bool IsCarryingRow, bool Knows, Ref<Node> Solved);

/// <summary>How many states a solution carries before one, how many of those go on from row to row, and how many totals before one.</summary>
[Fact(Combine.Sum)] public readonly partial record struct StatesBefore(Ref<Node> Part, long Number);

[Fact(Combine.Sum)] public readonly partial record struct OnwardBefore(Ref<Node> Part, long Number);

[Fact(Combine.Sum)] public readonly partial record struct TotalsBefore(Ref<Node> Part, long Number);

[Fact(Combine.Sum)] public readonly partial record struct StatesCarried(Ref<Node> Solved, long Number);

[Fact(Combine.Sum)] public readonly partial record struct StatesOnward(Ref<Node> Solved, long Number);

/// <summary>The partitions in which all that is done for a row of a solution is quick. See <see cref="IsQuickAlong"/>.</summary>
[Fact(Combine.Union)] public readonly partial record struct QuickIn(Ref<Node> Solved, Ref<Partition> In);

/// <summary>Finds what the bodies are about.</summary>
[Stage(Reads = [
    typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(GoingAlong), typeof(FoldCommand), typeof(Folding),
    typeof(FoldedResult), typeof(HasMaps), typeof(Slot), typeof(Carries), typeof(IsQuickAlong), typeof(ClassedBy)])]
public static class SolvedReading
{
    static bool IsOnward(Ref<Node> node) => node.Kind == NodeKind.CarriedState && node.Operator == 0;

    [Rule] static Facts<StatesCarried> States(Table<Inside> parts) => from part in parts.Rows where part.Part.Kind == NodeKind.CarriedState select new StatesCarried(part.Of, 1);

    [Rule] static Facts<StatesOnward> Onward(Table<Inside> parts) => from part in parts.Rows where IsOnward(part.Part) select new StatesOnward(part.Of, 1);

    [Rule]
    static Facts<StatesBefore> Before(Table<Inside> parts, Table<Inside> others) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.CarriedState
        join other in others.Rows on part.Of equals other.Of
        where other.Part.Kind == NodeKind.CarriedState && other.Place < part.Place
        select new StatesBefore(part.Part, 1);

    [Rule]
    static Facts<OnwardBefore> OnwardOnes(Table<Inside> parts, Table<Inside> others) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.CarriedState
        join other in others.Rows on part.Of equals other.Of
        where IsOnward(other.Part) && other.Place < part.Place
        select new OnwardBefore(part.Part, 1);

    [Rule]
    static Facts<TotalsBefore> Totals(Table<Inside> parts, Table<Inside> others) =>
        from part in parts.Rows
        where part.Part.Kind == NodeKind.CarriedTotal
        join other in others.Rows on part.Of equals other.Of
        where other.Part.Kind == NodeKind.CarriedTotal && other.Place < part.Place
        select new TotalsBefore(part.Part, 1);

    [Rule] static Facts<QuickIn> Quick(Table<IsQuickAlong> all) => from one in all select new QuickIn(one.Solved, one.In);

    [Rule] static Facts<AlongBody> Whole(Table<GoingAlong> all) => from one in all.Rows select new AlongBody(one, false, new Label(Parameter.AlongKernel, one.At.At, 0));

    [Rule] static Facts<AlongBody> Measured(Table<GoingAlong> all) => from one in all.Rows where one.Solved.Carries select new AlongBody(one, true, new Label(Parameter.AlongMeasure, one.At.At, 0));

    [Rule]
    static Facts<ClassBody> Classed(Table<GoingAlong> all, Table<ClassedBy> classed) =>
        from one in all.Rows join found in classed on one.Solved equals found.Solved select new ClassBody(one, new Label(Parameter.AlongClassify, one.At.At, 0));

    // Nothing is carried in it, so nothing of what is done with what is carried is there.
    [Rule] static Facts<RowPart> Classifying(Table<ClassBody> all) => from one in all select new RowPart(one.Of.In, one.Body, 1, true, true, false, true, one.Of.Solved);

    [Rule] static Facts<FoldBody> Folds(Table<FoldCommand> all) => from one in all.Rows where FoldDividing.HasKernel(one.Do) select new FoldBody(one, FoldDividing.BodyOf(one));

    [Rule] static Facts<RowPart> Along(Table<AlongBody> all) => from one in all select new RowPart(one.Of.In, one.Body, 1, true, one.IsMeasure, true, true, one.Of.Solved);

    [Rule]
    static Facts<RowPart> OnCards(Table<FoldBody> all) =>
        from one in all.Rows
        where one.Of.Number >= Fold.Update
        from slot in one.Of.Of.In.Slots.Part(1, one.Of.Do == CommandKind.Fold ? 2 : 1).Rows
        select new RowPart(one.Of.Of.In, one.Body, one.Of.Do == CommandKind.Fold ? slot.Number : 0, false, false, one.Of.Do == CommandKind.Fold, one.Of.Do != CommandKind.Fold || slot.Number == 2, one.Of.Of.Solved);
}

/// <summary>What the marks of a solution are of.</summary>
static class SolvedMarks
{
    // For the solution itself: where the range that it goes over begins and how many rows it has, the row in it, and on cards the sums of the
    // numbers of states.
    public const int First = 0, Count = 1, Row = 2, Start = 1 << 16, Next = 1 << 17;

    // For something that is carried: the variable that has it on the CPU, what it is before a row and what it becomes, both as a value, and what
    // it starts with. For states on cards there are numbers: of the state before the row, of that which it starts with and of the next, each also
    // multiplied, and whether a range begins at the row.
    public const int Variable = 0, Before = 1, After = 2, Starts = 3, Amount = 4, Digit = 5, StartDigit = 6, ScaledStart = 7, NextDigit = 8, ScaledNext = 9, Quotient = 10, Begins = 11, HasBegun = 12, FoundAfter = 13;

    // For a result: whether there is one, as a condition, as a number and as a reference, and the row that it goes to.
    public const int Holds = 0, IsOne = 1, Reference = 2, To = 3;

    // What the fact that a result gives has in a column: the value, which is marked at its expression, and, for a row without a fact that stays with
    // it, the same or no reference. The latter depends on whether the result has one, so it is marked at the result, one mark for each column.
    public const int ColumnValue = 20, ReferredColumns = 64;

    public static Mark Of(Ref<Node> node, int role) => new(node.Number, role);

    /// <summary>What a part is given.</summary>
    public static Mark Given(Ref<Node> solved, int number) => Say.MarkOf(solved.Number, Say.Given + number, 0);

    public static Label Nowhere() => new(Parameter.RowNumber, 0, 0);

    public static Mark Number(int value) => new(Marks.Literal, value);

    // The order in what is done for a row. The first are from a range to its rows, and names. Then come the steps, each with its phase and its
    // place, and at last where conditions end.
    public const int Opening = 1, Going = 2, Inside = 3, Looking = 4, Known = 5, Steps = 1 << 26, Ending = 1 << 30;

    /// <summary>The order in a step.</summary>
    public const int Asks = 0, Notes = 1, Gives = 2, Closes = 1 << 20;
}

/// <summary>What the kernels say of names, rows and what is carried.</summary>
[Stage(Reads = [
    typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot), typeof(RowPart), typeof(AlongBody), typeof(FoldBody),
    typeof(FoldCommand), typeof(Folding), typeof(GoingAlong), typeof(HeldFor), typeof(DigitOf), typeof(StatesBefore), typeof(OnwardBefore), typeof(TotalsBefore), typeof(StatesCarried), typeof(StatesOnward), typeof(TotalsOf),
    typeof(RowOfAll), typeof(UsesOwner), typeof(IsTabled), typeof(IsReadAfter)])]
public static class CarryTelling
{
    static bool IsOver(Ref<Node> solved) => solved.First is { } rows && rows.Kind == NodeKind.Expand;

    // Rows. On the CPU a range is gone over in the kernel. On cards its rows are those of the kernel.

    [Rule]
    static Facts<Binding> OwnRow(Table<AlongBody> all) =>
        from one in all.Rows
        from rows in one.Of.Solved.First
        from row in rows.Kind == NodeKind.Scan ? rows.First : rows.First is { } owner ? owner.First : null
        select new Binding(one.Of.In, one.Body, new Moment(1, 0, 0), row, BoundAs.Row, null, Marks.Kernel(), new Label(Parameter.RowNumber, 0, 0));

    [Rule]
    static Facts<Reckoning> Ranges(Table<AlongBody> all) =>
        from one in all.Rows
        from rows in one.Of.Solved.First
        where rows.Kind == NodeKind.Expand
        from range in rows.Second
        from slot in one.Of.In.Slots.Part(0, 2).Rows
        select new Reckoning(
            one.Of.In, one.Body, SolvedMarks.Of(one.Of.Solved, SolvedMarks.First + slot.Number), Reckoned.Leaf, slot.Number, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), range, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GoesOver(Table<AlongBody> all) =>
        from one in all.Rows
        where IsOver(one.Of.Solved)
        let solved = one.Of.Solved
        select new Happens(
            one.Of.In, one.Body, new Moment(1, SolvedMarks.Going, 0), Happening.Over, 0, SolvedMarks.Nowhere(), SolvedMarks.Of(solved, SolvedMarks.First), SolvedMarks.Of(solved, SolvedMarks.Count),
            SolvedMarks.Of(solved, SolvedMarks.Row), null, null, SolvedMarks.Nowhere());

    [Rule]
    static Facts<Binding> RowsOver(Table<AlongBody> all) =>
        from one in all.Rows
        from rows in one.Of.Solved.First
        where rows.Kind == NodeKind.Expand
        from row in rows.Third
        select new Binding(one.Of.In, one.Body, new Moment(1, SolvedMarks.Inside, 0), row, BoundAs.Row, null, SolvedMarks.Of(one.Of.Solved, SolvedMarks.Row), new Label(Parameter.RowNumber, 0, 0));

    /// <summary>What a row finds in columns, as what trees gave it.</summary>
    [Rule]
    static Facts<Binding> Held(Table<RowPart> all, Table<HeldFor> held) =>
        from one in all.Rows
        join value in held.Rows on new { one.In, Solution = one.Solved } equals new { value.In, value.Solution }
        where value.As == Located.Columns
        select new Binding(
            one.In, one.Body, new Moment(one.Part, SolvedMarks.Inside, 1), value.Variable, BoundAs.Held, one.Solved, one.IsAlong && IsOver(one.Solved) ? SolvedMarks.Of(one.Solved, SolvedMarks.Row) : Marks.Kernel(), new Label(Parameter.RowNumber, 0, 0));

    [Rule]
    static Facts<Binding> HeldRows(Table<RowPart> all, Table<HeldFor> held) =>
        from one in all.Rows
        where !one.IsAlong
        join value in held.Rows on new { one.In, Solution = one.Solved } equals new { value.In, value.Solution }
        where value.As == Located.Row
        select new Binding(one.In, one.Body, new Moment(one.Part, SolvedMarks.Inside, 1), value.Variable, BoundAs.Row, null, Marks.Kernel(), new Label(Parameter.RowNumber, 0, 0));

    [Rule]
    static Facts<Binding> Names(Table<RowPart> all, Table<Inside> parts) =>
        from one in all.Rows
        join part in parts.Rows on one.Solved equals part.Of
        where part.Part.Kind == NodeKind.Named
        from variable in part.Part.First
        select new Binding(one.In, one.Body, new Moment(one.Part, SolvedMarks.Inside, 2), variable, BoundAs.Value, part.Part.Second, Marks.Kernel(), new Label(Parameter.RowNumber, 0, 0));

    // What is carried on the CPU: a variable that rows change. What is carried to a row is what it was before the row changed anything. So the
    // changes may come in any order.

    internal static Mark VariableOf(Ref<Node> solved, Ref<Node> part) =>
        part.Kind == NodeKind.CarriedTotal ? SolvedMarks.Given(solved, (int)solved.StatesOnward + (int)part.TotalsBefore)
        : part.Operator == 0 ? SolvedMarks.Given(solved, (int)part.OnwardBefore) : SolvedMarks.Of(part, SolvedMarks.Variable);

    static bool IsCarried(Ref<Node> part) => part.Kind is NodeKind.CarriedTotal or NodeKind.CarriedState;

    [Rule]
    static Facts<Reckoning> Starts(Table<AlongBody> all, Table<Inside> parts) =>
        from one in all.Rows
        join part in parts.Rows on one.Of.Solved equals part.Of
        where part.Part.Kind == NodeKind.CarriedState
        select new Reckoning(
            one.Of.In, one.Body, SolvedMarks.Of(part.Part, SolvedMarks.Starts), Reckoned.Under, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), part.Part.Third, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesStarts(Table<AlongBody> all, Table<Inside> parts) =>
        from one in all.Rows
        join part in parts.Rows on one.Of.Solved equals part.Of
        where part.Part.Kind == NodeKind.CarriedState && part.Part.Operator == 0 && (one.IsMeasure || !part.Part.IsTabled)
        select new Happens(
            one.Of.In, one.Body, new Moment(0, 0, part.Place), Happening.GiveAll, 0, SolvedMarks.Nowhere(), SolvedMarks.Of(part.Part, SolvedMarks.Starts), Marks.Kernel(), Marks.Kernel(), null, null, SolvedMarks.Nowhere());

    [Rule]
    static Facts<Happens> StartsAgain(Table<AlongBody> all, Table<Inside> parts) =>
        from one in all.Rows
        join part in parts.Rows on one.Of.Solved equals part.Of
        where part.Part.Kind == NodeKind.CarriedState && part.Part.Operator != 0
        select new Happens(
            one.Of.In, one.Body, new Moment(1, SolvedMarks.Opening, part.Place), Happening.VaryAll, 0, SolvedMarks.Nowhere(), SolvedMarks.Of(part.Part, SolvedMarks.Starts), Marks.Kernel(),
            SolvedMarks.Of(part.Part, SolvedMarks.Variable), null, null, SolvedMarks.Nowhere());

    [Rule]
    static Facts<Happens> Looks(Table<AlongBody> all, Table<Inside> parts) =>
        from one in all.Rows
        join part in parts.Rows on one.Of.Solved equals part.Of
        where IsCarried(part.Part) && (one.IsMeasure || !part.Part.IsTabled)
        select new Happens(
            one.Of.In, one.Body, new Moment(1, SolvedMarks.Looking, part.Place), Happening.LookAll, 0, SolvedMarks.Nowhere(), VariableOf(one.Of.Solved, part.Part), Marks.Kernel(),
            SolvedMarks.Of(part.Part, SolvedMarks.Before), null, null, SolvedMarks.Nowhere());

    [Rule]
    static Facts<Binding> Carried(Table<RowPart> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.IsCarryingRow && one.Knows
        join part in parts.Rows on one.Solved equals part.Of
        where IsCarried(part.Part)
        from variable in part.Part.First
        select new Binding(one.In, one.Body, new Moment(one.Part, SolvedMarks.Known, 0), variable, BoundAs.Marked, null, SolvedMarks.Of(part.Part, SolvedMarks.Before), new Label(Parameter.RowNumber, 0, 0));

    // On cards: totals are given, and states are the digits of a number.

    [Rule]
    static Facts<Binding> StatesWithout(Table<RowPart> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.IsCarryingRow && !one.Knows
        join part in parts.Rows on one.Solved equals part.Of
        where part.Part.Kind == NodeKind.CarriedState
        from variable in part.Part.First
        select new Binding(one.In, one.Body, new Moment(one.Part, SolvedMarks.Known, 0), variable, BoundAs.Marked, null, SolvedMarks.Of(part.Part, SolvedMarks.Before), new Label(Parameter.RowNumber, 0, 0));

    [Rule]
    static Facts<Binding> StatesAfter(Table<RowPart> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.IsCarryingRow && !one.IsAlong
        join part in parts.Rows on one.Solved equals part.Of
        where part.Part.Kind == NodeKind.CarriedState
        from variable in part.Part.Second
        join next in parts.Rows on new { Of = part.Part, Role = 3 } equals new { next.Of, next.Role }
        select new Binding(one.In, one.Body, new Moment(one.Part, SolvedMarks.Known, 1), variable, BoundAs.Value, next.Part, Marks.Kernel(), new Label(Parameter.RowNumber, 0, 0));

    /// <summary>How something is computed for a state on a card.</summary>
    static Reckoned WordOf(int role, bool isOnly, bool restarts) => role switch
    {
        SolvedMarks.Before => Reckoned.State,
        SolvedMarks.Digit => restarts ? Reckoned.Choice : isOnly ? Reckoned.Same : Reckoned.Operation,
        SolvedMarks.StartDigit or SolvedMarks.NextDigit => Reckoned.NumberOfState,
        SolvedMarks.Begins => Reckoned.Column,
        SolvedMarks.HasBegun => Reckoned.IsRow,
        _ => Reckoned.Operation,
    };

    static int NumberFor(int role, int states) => role is SolvedMarks.Digit or SolvedMarks.Amount ? (int)BinaryKind.Remainder : role == SolvedMarks.Quotient ? (int)BinaryKind.Divide : (int)BinaryKind.Multiply;

    static Mark FirstFor(Ref<Node> solved, Ref<Node> state, int role) => role switch
    {
        SolvedMarks.Before => SolvedMarks.Of(state, SolvedMarks.Digit),
        SolvedMarks.Digit => state.Operator != 0 ? SolvedMarks.Of(state, SolvedMarks.HasBegun) : solved.StatesCarried == 1 ? SolvedMarks.Given(solved, 0) : SolvedMarks.Of(state, SolvedMarks.Quotient),
        SolvedMarks.Amount => SolvedMarks.Of(state, SolvedMarks.Quotient),
        SolvedMarks.StartDigit => SolvedMarks.Of(state, SolvedMarks.Starts),
        SolvedMarks.NextDigit => SolvedMarks.Of(state, SolvedMarks.After),
        SolvedMarks.ScaledStart => SolvedMarks.Of(state, SolvedMarks.StartDigit),
        SolvedMarks.ScaledNext => SolvedMarks.Of(state, SolvedMarks.NextDigit),
        SolvedMarks.Quotient => SolvedMarks.Given(solved, 0),
        SolvedMarks.HasBegun => SolvedMarks.Of(state, SolvedMarks.Begins),
        _ => Marks.Kernel(),
    };

    static Mark SecondFor(Ref<Node> state, int role, int states, int by) => role switch
    {
        SolvedMarks.Digit => state.Operator != 0 ? SolvedMarks.Of(state, SolvedMarks.StartDigit) : SolvedMarks.Number(states),
        SolvedMarks.Amount => SolvedMarks.Number(states),
        SolvedMarks.ScaledStart or SolvedMarks.ScaledNext or SolvedMarks.Quotient => SolvedMarks.Number(by),
        _ => Marks.Kernel(),
    };

    /// <summary>The digit that was carried, where a state may begin again.</summary>
    static Mark CarriedDigit(Ref<Node> solved, Ref<Node> state) => solved.StatesCarried == 1 ? SolvedMarks.Given(solved, 0) : SolvedMarks.Of(state, SolvedMarks.Amount);

    static bool IsNeeded(int role) => role is SolvedMarks.Before or SolvedMarks.Amount or >= SolvedMarks.Digit and <= SolvedMarks.HasBegun;

    [Rule]
    static Facts<Reckoning> Digits(Table<FoldBody> all, Table<Inside> parts, Table<DigitOf> digits) =>
        from one in all.Rows
        where one.Of.Do == CommandKind.Fold
        let solved = one.Of.Of.Solved
        join part in parts.Rows on solved equals part.Of
        join digit in digits.Rows on part.Part equals digit.State
        from slot in one.Of.Of.In.Slots.Part(0, SolvedMarks.HasBegun + 1).Rows
        where IsNeeded(slot.Number)
        select new Reckoning(
            one.Of.Of.In, one.Body, SolvedMarks.Of(part.Part, slot.Number), WordOf(slot.Number, solved.StatesCarried == 1, part.Part.Operator != 0), NumberFor(slot.Number, digit.Number),
            Fold.BeginsAt(solved.Number, solved.RowOfAll is not null && !solved.UsesOwner), SolvedMarks.Nowhere(), part.Part.Third, FirstFor(solved, part.Part, slot.Number),
            SecondFor(part.Part, slot.Number, digit.Number, digit.Base), CarriedDigit(solved, part.Part));

    [Rule]
    static Facts<Reckoning> StartsOnCards(Table<FoldBody> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.Of.Do == CommandKind.Fold
        join part in parts.Rows on one.Of.Of.Solved equals part.Of
        where part.Part.Kind == NodeKind.CarriedState
        select new Reckoning(
            one.Of.Of.In, one.Body, SolvedMarks.Of(part.Part, SolvedMarks.Starts), Reckoned.Under, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), part.Part.Third, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    /// <summary>What a state becomes, and how much a total gets.</summary>
    [Rule]
    static Facts<Reckoning> Becomes(Table<RowPart> all, Table<Inside> parts, Table<Inside> values) =>
        from one in all.Rows
        where (one.IsAlong && one.IsCarryingRow) || (!one.IsAlong && one.Part == 1)
        join part in parts.Rows on one.Solved equals part.Of
        where IsCarried(part.Part)
        join value in values.Rows on part.Part equals value.Of
        where value.Role == (part.Part.Kind == NodeKind.CarriedState ? 3 : 1)
        select new Reckoning(
            one.In, one.Body, SolvedMarks.Of(part.Part, SolvedMarks.After), Reckoned.Under, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), value.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> TotalsOnCards(Table<FoldBody> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.Of.Do == CommandKind.Fold
        let solved = one.Of.Of.Solved
        join part in parts.Rows on solved equals part.Of
        where part.Part.Kind == NodeKind.CarriedTotal
        select new Reckoning(
            one.Of.Of.In, one.Body, SolvedMarks.Of(part.Part, SolvedMarks.Before), Reckoned.Same, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), null, SolvedMarks.Given(solved, 1 + (int)part.Part.TotalsBefore),
            Marks.Kernel(), Marks.Kernel());

    // The number of all states together, at first and after the row.

    static Mark SumBefore(Ref<Node> solved, Ref<Node> state, int sums) => state.StatesBefore == 0 ? SolvedMarks.Number(0) : SolvedMarks.Of(solved, sums + (int)state.StatesBefore);

    [Rule]
    static Facts<Reckoning> Sums(Table<FoldBody> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.Of.Do == CommandKind.Fold
        let solved = one.Of.Of.Solved
        join part in parts.Rows on solved equals part.Of
        where part.Part.Kind == NodeKind.CarriedState
        from slot in one.Of.Of.In.Slots.Part(0, 2).Rows
        let sums = slot.Number == 0 ? SolvedMarks.Start : SolvedMarks.Next
        select new Reckoning(
            one.Of.Of.In, one.Body, SolvedMarks.Of(solved, sums + (int)part.Part.StatesBefore + 1), Reckoned.Operation, (int)BinaryKind.Add, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), null,
            SumBefore(solved, part.Part, sums), SolvedMarks.Of(part.Part, slot.Number == 0 ? SolvedMarks.ScaledStart : SolvedMarks.ScaledNext), Marks.Kernel());

    static Mark SumOf(Ref<Node> solved, int sums) => solved.StatesCarried == 0 ? SolvedMarks.Number(0) : SolvedMarks.Of(solved, sums + (int)solved.StatesCarried);

    [Rule]
    static Facts<Happens> GivesSums(Table<FoldBody> all) =>
        from one in all.Rows
        where one.Of.Do == CommandKind.Fold
        from slot in one.Of.Of.In.Slots.Part(0, 3).Rows
        select new Happens(
            one.Of.Of.In, one.Body, new Moment(slot.Number, SolvedMarks.Steps, 0), Happening.Give, 0, SolvedMarks.Nowhere(), SumOf(one.Of.Of.Solved, slot.Number == 0 ? SolvedMarks.Start : SolvedMarks.Next),
            Marks.Kernel(), Marks.Kernel(), null, null, SolvedMarks.Nowhere());

    [Rule]
    static Facts<Happens> GivesAmounts(Table<FoldBody> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.Of.Do == CommandKind.Fold
        join part in parts.Rows on one.Of.Of.Solved equals part.Of
        where part.Part.Kind == NodeKind.CarriedTotal
        from slot in one.Of.Of.In.Slots.Part(1, 2).Rows
        select new Happens(
            one.Of.Of.In, one.Body, new Moment(slot.Number, SolvedMarks.Steps, 1 + part.Place), Happening.Give, 0, SolvedMarks.Nowhere(), SolvedMarks.Of(part.Part, SolvedMarks.After), Marks.Kernel(), Marks.Kernel(),
            null, null, SolvedMarks.Nowhere());
}

/// <summary>
/// What the kernel that finds the classes of rows does for a row: it says what each cut is, with the parameters of the functions that they are
/// in given what the rows give them, and writes the number that has a bit for each.
/// </summary>
[Stage(Reads = [typeof(Partition), typeof(Owner), typeof(Inside), typeof(GoingAlong), typeof(ClassBody), typeof(ClassedBy), typeof(Cut), typeof(CutsBefore), typeof(CutCount), typeof(PassedTo), typeof(Moves), typeof(Node)])]
public static class ClassTelling
{
    // Marks of a cut, and of the solution the numbers that the first cuts make together.
    const int Said = 40, Bit = 41, Sum = 1 << 18;

    static Mark SumOf(Ref<Node> solved, int cuts) => cuts == 0 ? SolvedMarks.Number(0) : SolvedMarks.Of(solved, Sum + cuts);

    [Rule]
    static Facts<Binding> OwnRow(Table<ClassBody> all) =>
        from one in all.Rows
        from rows in one.Of.Solved.First
        from row in rows.First
        select new Binding(one.Of.In, one.Body, new Moment(1, 0, 0), row, BoundAs.Row, null, Marks.Kernel(), new Label(Parameter.RowNumber, 0, 0));

    [Rule]
    static Facts<Binding> Parameters(Table<ClassBody> all, Table<ClassedBy> classed, Table<PassedTo> given) =>
        from one in all.Rows
        join found in classed on one.Of.Solved equals found.Solved
        join argument in given on found.State equals argument.State
        where !argument.State.Moves.Contains(argument.Argument)
        select new Binding(one.Of.In, one.Body, new Moment(1, SolvedMarks.Inside, 2), argument.Parameter, BoundAs.Value, argument.Argument, Marks.Kernel(), new Label(Parameter.RowNumber, 0, 0));

    [Rule]
    static Facts<Reckoning> Values(Table<ClassBody> all, Table<ClassedBy> classed, Table<Cut> cuts) =>
        from one in all.Rows
        join found in classed on one.Of.Solved equals found.Solved
        join cut in cuts on found.State equals cut.State
        select new Reckoning(
            one.Of.In, one.Body, SolvedMarks.Of(cut.Node, Said), Reckoned.Under, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), cut.Node, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Bits(Table<ClassBody> all, Table<ClassedBy> classed, Table<Cut> cuts, Table<CutsBefore> before) =>
        from one in all.Rows
        join found in classed on one.Of.Solved equals found.Solved
        join cut in cuts on found.State equals cut.State
        join place in before on new { cut.State, cut.Node } equals new { place.State, place.Node }
        select new Reckoning(
            one.Of.In, one.Body, SolvedMarks.Of(cut.Node, Bit), Reckoned.Choice, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), null, SolvedMarks.Of(cut.Node, Said),
            SolvedMarks.Number(1 << (int)place.Number), SolvedMarks.Number(0));

    [Rule]
    static Facts<Reckoning> Sums(Table<ClassBody> all, Table<ClassedBy> classed, Table<CutsBefore> before) =>
        from one in all.Rows
        join found in classed on one.Of.Solved equals found.Solved
        join place in before on found.State equals place.State
        select new Reckoning(
            one.Of.In, one.Body, SolvedMarks.Of(one.Of.Solved, Sum + (int)place.Number + 1), Reckoned.Operation, (int)BinaryKind.Add, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), null,
            SumOf(one.Of.Solved, (int)place.Number), SolvedMarks.Of(place.Node, Bit), Marks.Kernel());

    [Rule]
    static Facts<Happens> Writes(Table<ClassBody> all, Table<ClassedBy> classed) =>
        from one in all.Rows
        join found in classed on one.Of.Solved equals found.Solved
        select new Happens(
            one.Of.In, one.Body, new Moment(1, SolvedMarks.Steps, 0), Happening.Put, 0, new Label(Parameter.AlongClass, one.Of.At.At, 0), SumOf(one.Of.Solved, (int)found.State.CutCount), Marks.Kernel(), Marks.Kernel(),
            null, null, SolvedMarks.Nowhere());
}

/// <summary>What the kernels do for a row, step by step.</summary>
[Stage(Reads = [
    typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot), typeof(RowPart), typeof(AlongBody), typeof(FoldBody),
    typeof(FoldCommand), typeof(Folding), typeof(FoldedResult), typeof(HasMaps), typeof(CountedBefore), typeof(GoingAlong), typeof(ResultAlong), typeof(AlongStep), typeof(QuickIn),
    typeof(StatesOnward), typeof(OnwardBefore), typeof(TotalsBefore), typeof(TotalsOf), typeof(RowOfAll), typeof(IsTabled), typeof(IsReadAfter)])]
public static class ResultTelling
{
    static int PartOf(Ref<AlongStep> step) => 2 * SolvedMarks.Steps + step.Place;

    static bool IsDone(Ref<AlongBody> one, Ref<AlongStep> step) => !one.IsMeasure || step.Node.Kind != NodeKind.Result;

    // What is carried on the CPU.

    [Rule]
    static Facts<Binding> StaysSo(Table<AlongBody> all, Table<AlongStep> steps) =>
        from one in all.Rows
        join step in steps.Rows on one.Of.Solved equals step.Solved
        where step.Node.Kind == NodeKind.CarriedState && (one.IsMeasure || !step.Node.IsTabled)
        from variable in step.Node.Second
        select new Binding(
            one.Of.In, one.Body, new Moment(1, PartOf(step), 0), variable, BoundAs.Marked, null, SolvedMarks.Of(step.Node, SolvedMarks.After), new Label(Parameter.RowNumber, 0, 0));

    // A state that a table finds is in a column, which was filled before the rows are gone over, and so is what it is after each row, if anything
    // asks.

    [Rule]
    static Facts<Reckoning> FromTable(Table<AlongBody> all, Table<Inside> parts) =>
        from one in all.Rows
        where !one.IsMeasure
        from slot in one.Of.In.Slots.Part(0, one.Of.Solved.IsReadAfter ? 2 : 1).Rows
        join part in parts.Rows on one.Of.Solved equals part.Of
        where part.Part.Kind == NodeKind.CarriedState && part.Part.IsTabled
        from variable in part.Part.First
        from type in variable.Type
        select new Reckoning(
            one.Of.In, one.Body, SolvedMarks.Of(part.Part, slot.Number == 0 ? SolvedMarks.Before : SolvedMarks.FoundAfter),
            type.Form == TypeForm.Primitive && type.Primitive == Primitive.Bool ? Reckoned.Flag : Reckoned.Stored, 0,
            new Label(slot.Number == 0 ? Parameter.AlongBefore : Parameter.AlongAfter, one.Of.At.At, 0), SolvedMarks.Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Binding> StaysSoTabled(Table<AlongBody> all, Table<AlongStep> steps) =>
        from one in all.Rows
        where !one.IsMeasure
        join step in steps.Rows on one.Of.Solved equals step.Solved
        where step.Node.Kind == NodeKind.CarriedState && step.Node.IsTabled && one.Of.Solved.IsReadAfter
        from variable in step.Node.Second
        select new Binding(
            one.Of.In, one.Body, new Moment(1, PartOf(step), 0), variable, BoundAs.Marked, null, SolvedMarks.Of(step.Node, SolvedMarks.FoundAfter), new Label(Parameter.RowNumber, 0, 0));

    [Rule]
    static Facts<Reckoning> Totals(Table<AlongBody> all, Table<AlongStep> steps) =>
        from one in all.Rows
        join step in steps.Rows on one.Of.Solved equals step.Solved
        where step.Node.Kind == NodeKind.CarriedTotal
        select new Reckoning(
            one.Of.In, one.Body, SolvedMarks.Of(step.Node, SolvedMarks.Amount), Reckoned.Operation, (int)BinaryKind.Add, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), null,
            SolvedMarks.Of(step.Node, SolvedMarks.Before), SolvedMarks.Of(step.Node, SolvedMarks.After), Marks.Kernel());

    [Rule]
    static Facts<Happens> Carries(Table<AlongBody> all, Table<AlongStep> steps) =>
        from one in all.Rows
        join step in steps.Rows on one.Of.Solved equals step.Solved
        where step.Node.Kind is NodeKind.CarriedTotal or NodeKind.CarriedState && (one.IsMeasure || !step.Node.IsTabled)
        select new Happens(
            one.Of.In, one.Body, new Moment(1, PartOf(step), SolvedMarks.Gives), Happening.SetAll, 0, SolvedMarks.Nowhere(), CarryTelling.VariableOf(one.Of.Solved, step.Node),
            SolvedMarks.Of(step.Node, step.Node.Kind == NodeKind.CarriedTotal ? SolvedMarks.Amount : SolvedMarks.After), Marks.Kernel(), null, null, SolvedMarks.Nowhere());

    // Results on the CPU.

    [Rule]
    static Facts<ToldResult> OnCpu(Table<AlongBody> all, Table<AlongStep> steps, Table<ResultAlong> results) =>
        from one in all.Rows
        where !one.IsMeasure
        join result in results.Rows on new { one.Of.In, one.Of.At } equals new { result.In, result.At }
        join step in steps.Rows on result.Result equals step.Node
        let isQuick = one.Of.Solved.QuickIn.Contains(one.Of.In)
        select new ToldResult(
            one.Of.In, one.Body, 1, PartOf(step), result.Item, result.Result, result.Goes, !isQuick, false, isQuick, new Label(Parameter.AlongResults, one.Of.At.At, Labels.InRecord(result.Item, 2, 0)), SolvedMarks.Nowhere(), -1);

    // On cards. What goes to places has a kernel of its own. Others are stored for every row, or where a total says.

    [Rule]
    static Facts<ToldResult> OnCards(Table<FoldBody> all, Table<FoldedResult> results) =>
        from one in all.Rows
        where one.Of.Number == Fold.All
        join result in results.Rows on one.Of.Of equals result.Of
        where result.Goes != Landing.Place
        let hasMaps = result.Of.HasMaps
        select new ToldResult(
            one.Of.Of.In, one.Body, hasMaps ? 2 : 0, 2 * SolvedMarks.Steps + result.Number, result.Number, result.Result, result.Goes, result.IsCounted, result.HasFlags, false,
            Fold.Column(result.Of.Solved.Number, hasMaps, result.Number, 0), Fold.Flags(result.Of.Solved.Number, hasMaps, result.Number),
            result.IsCounted ? 1 + (int)result.Of.Solved.TotalsOf + (int)result.CountedBefore : -1);

    [Rule]
    static Facts<ToldResult> ToPlaces(Table<FoldBody> all) =>
        from one in all.Rows
        from result in one.Of.For
        where one.Of.Do == CommandKind.Update
        select new ToldResult(one.Of.Of.In, one.Body, 0, 2 * SolvedMarks.Steps, result.Number, result.Result, Landing.Place, true, false, false, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), -1);

    /// <summary>How many rows have a result is one of the totals, so each says whether it has one.</summary>
    [Rule]
    static Facts<Reckoning> Ones(Table<FoldBody> all, Table<FoldedResult> results) =>
        from one in all.Rows
        where one.Of.Do == CommandKind.Fold
        join result in results.Rows on one.Of.Of equals result.Of
        where result.IsCounted
        select new Reckoning(
            one.Of.Of.In, one.Body, SolvedMarks.Of(result.Result, SolvedMarks.IsOne), Reckoned.Choice, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), null, SolvedMarks.Of(result.Result, SolvedMarks.Holds),
            SolvedMarks.Number(1), SolvedMarks.Number(0));

    [Rule]
    static Facts<Happens> GivesOnes(Table<FoldBody> all, Table<FoldedResult> results) =>
        from one in all.Rows
        where one.Of.Do == CommandKind.Fold
        join result in results.Rows on one.Of.Of equals result.Of
        where result.IsCounted
        from slot in one.Of.Of.In.Slots.Part(1, 2).Rows
        select new Happens(
            one.Of.Of.In, one.Body, new Moment(slot.Number, SolvedMarks.Steps, (1 << 20) + result.Number), Happening.Give, 0, SolvedMarks.Nowhere(), SolvedMarks.Of(result.Result, SolvedMarks.IsOne), Marks.Kernel(),
            Marks.Kernel(), null, null, SolvedMarks.Nowhere());
}

/// <summary>A result that a kernel gives, and how.</summary>
/// <param name="Part">The part of the body, and when it comes there.</param>
/// <param name="IsAsked">Whether it is only given if there is one, and whether each row says whether it has one.</param>
/// <param name="IsQuick">Whether it is stored in any case, and the next one over it if it does not count.</param>
/// <param name="First">The columns that it goes to, and the one that says who has one.</param>
/// <param name="Given">Which of the numbers that the part is given is its place, or -1 if that is the row.</param>
[Fact(Combine.Any)] public readonly partial record struct ToldResult(
    Ref<Partition> In, Label Body, int Part, int When, int Number, Ref<Node> Result, Landing Goes, bool IsAsked, bool HasFlags, bool IsQuick, Label First, Label Flags, int Given);

/// <summary>Says how each result is given.</summary>
[Stage(Reads = [
    typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot), typeof(ToldResult), typeof(RowOfAll), typeof(FoldBody),
    typeof(FoldCommand), typeof(Folding)])]
public static class GivingTelling
{
    static bool IsCpu(Ref<ToldResult> one) => one.In.Target == Target.Cpu;

    static Ref<Node> SolvedOf(Ref<ToldResult> one) => one.Result.Owner.Root;

    static Moment At(Ref<ToldResult> one, int order) => new(one.Part, one.When, order);

    static Mark Holds(Ref<ToldResult> one) => SolvedMarks.Of(one.Result, SolvedMarks.Holds);

    [Rule]
    static Facts<Reckoning> Conditions(Table<ToldResult> all) =>
        from one in all.Rows
        select new Reckoning(one.In, one.Body, Holds(one), Reckoned.Leaf, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), one.Result.First, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> Asks(Table<ToldResult> all) =>
        from one in all.Rows
        where one.IsAsked
        from slot in one.In.Slots.Part(0, 2).Rows
        select new Happens(
            one.In, one.Body, At(one, slot.Number == 0 ? SolvedMarks.Asks : SolvedMarks.Closes), slot.Number == 0 ? Happening.When : Happening.End, 0, SolvedMarks.Nowhere(), Holds(one), Marks.Kernel(), Marks.Kernel(), null,
            null, SolvedMarks.Nowhere());

    [Rule]
    static Facts<Happens> Flags(Table<ToldResult> all) =>
        from one in all.Rows
        where one.HasFlags
        select new Happens(one.In, one.Body, At(one, SolvedMarks.Notes), Happening.Put, 0, one.Flags, Holds(one), Marks.Kernel(), Marks.Kernel(), null, null, SolvedMarks.Nowhere());

    // What goes after what others gave.

    static bool GoesOn(Ref<ToldResult> one) => IsCpu(one) && one.Goes is Landing.Next or Landing.Bytes;

    static Happening AddOf(Ref<ToldResult> one) => one.Goes == Landing.Bytes ? Happening.Write : one.IsQuick ? Happening.MakeIf : Happening.Make;

    [Rule]
    static Facts<Happens> Adds(Table<ToldResult> all) =>
        from one in all.Rows
        where GoesOn(one)
        select new Happens(one.In, one.Body, At(one, SolvedMarks.Gives), AddOf(one), one.Number, one.First, Holds(one), Marks.Kernel(), Marks.Kernel(), one.Result.Second, null, SolvedMarks.Nowhere());

    // What has a row, which is that of the kernel, one that a total says, or the one that the result is about.

    static bool IsStored(Ref<ToldResult> one) => IsCpu(one) ? one.Goes == Landing.Every : one.Goes is Landing.Next or Landing.OwnPlace;

    static Mark RowOf(Ref<ToldResult> one) =>
        one.Goes == Landing.Every && IsCpu(one) ? SolvedMarks.Of(one.Result, SolvedMarks.To) : one.Given >= 0 ? SolvedMarks.Given(SolvedOf(one), one.Given) : Marks.Kernel();

    [Rule]
    static Facts<Reckoning> OwnRows(Table<ToldResult> all) =>
        from one in all.Rows
        where IsCpu(one) && one.Goes == Landing.Every
        from row in SolvedOf(one).RowOfAll
        select new Reckoning(
            one.In, one.Body, SolvedMarks.Of(one.Result, SolvedMarks.To), Reckoned.Leaf, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), row, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Values(Table<ToldResult> all, Table<Inside> columns) =>
        from one in all.Rows
        where IsStored(one)
        join column in columns.Rows on one.Result.Second equals (Ref<Node>?)column.Of
        select new Reckoning(
            one.In, one.Body, SolvedMarks.Of(column.Part, SolvedMarks.ColumnValue), Reckoned.Under, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), column.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    /// <summary>Whether a row without a fact that stays with it has no reference.</summary>
    static bool SaysNone(Ref<ToldResult> one) => !IsCpu(one) && one.Goes == Landing.OwnPlace && !one.HasFlags && !Carrying.IsAlways(one.Result.First);

    [Rule]
    static Facts<Reckoning> References(Table<ToldResult> all, Table<Inside> columns) =>
        from one in all.Rows
        where IsStored(one) && SaysNone(one)
        join column in columns.Rows on one.Result.Second equals (Ref<Node>?)column.Of
        select new Reckoning(
            one.In, one.Body, SolvedMarks.Of(one.Result, SolvedMarks.ReferredColumns + column.Place), Reckoned.Choice, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), null, Holds(one),
            SolvedMarks.Of(column.Part, SolvedMarks.ColumnValue), SolvedMarks.Number(-1));

    [Rule]
    static Facts<Happens> Stores(Table<ToldResult> all, Table<Inside> columns) =>
        from one in all.Rows
        where IsStored(one)
        join column in columns.Rows on one.Result.Second equals (Ref<Node>?)column.Of
        where one.Goes != Landing.OwnPlace || column.Place > 0
        select new Happens(
            one.In, one.Body, At(one, SolvedMarks.Gives + column.Place), SaysNone(one) ? Happening.Put : Happening.PutAll, 0, new Label(one.First.As, one.First.Of, one.First.Part + Labels.PartOf(column.Place, 0)),
            SaysNone(one) ? SolvedMarks.Of(one.Result, SolvedMarks.ReferredColumns + column.Place) : SolvedMarks.Of(column.Part, SolvedMarks.ColumnValue), RowOf(one), Marks.Kernel(), null, null, SolvedMarks.Nowhere());

    // A row that writes nothing has pieces without a length.
    [Rule]
    static Facts<Happens> Pieces(Table<ToldResult> all) =>
        from one in all.Rows
        where !IsCpu(one) && one.Goes == Landing.Bytes
        select new Happens(
            one.In, one.Body, At(one, SolvedMarks.Gives), Happening.PutPieces, one.HasFlags ? 1 : 0, new Label(one.First.As, one.First.Of, one.First.Part + 1), RowOf(one), Holds(one), Marks.Kernel(), one.Result.Second,
            null, SolvedMarks.Nowhere());

    // What goes to the places of rows.

    static bool IsGiven(Ref<ToldResult> one) => one.Goes == Landing.Place || (IsCpu(one) && one.Goes == Landing.OwnPlace);

    [Rule]
    static Facts<Reckoning> RowsGivenTo(Table<ToldResult> all, Table<Inside> columns) =>
        from one in all.Rows
        where IsGiven(one)
        join column in columns.Rows on one.Result.Second equals (Ref<Node>?)column.Of
        where column.Place == 0
        select new Reckoning(
            one.In, one.Body, SolvedMarks.Of(one.Result, SolvedMarks.To), Reckoned.Leaf, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), column.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> NotesFact(Table<ToldResult> all) =>
        from one in all.Rows
        where IsGiven(one)
        from output in one.Result.Second
        from fact in output.Declared
        where fact.Combine != Combining.Only
        select new Happens(
            one.In, one.Body, At(one, SolvedMarks.Notes), Happening.Note, 0, new Label(Parameter.PlaceIsThere, fact.Number, 0), SolvedMarks.Of(one.Result, SolvedMarks.To), Marks.Kernel(), Marks.Kernel(), null, null,
            SolvedMarks.Nowhere());

    // Where only one rule gives a row's fact, and only once, there cannot be two.
    [Rule]
    static Facts<Happens> ChangesFact(Table<ToldResult> all, Table<Inside> columns) =>
        from one in all.Rows
        where IsGiven(one)
        from output in one.Result.Second
        from fact in output.Declared
        join column in columns.Rows on output equals column.Of
        where column.Place == 1
        select new Happens(
            one.In, one.Body, At(one, SolvedMarks.Gives), BodyTelling.ChangeBy(fact.Combine), one.Goes == Landing.OwnPlace ? 1 : 0, new Label(Parameter.PlaceValue, fact.Number, 1),
            SolvedMarks.Of(one.Result, SolvedMarks.To), Marks.Kernel(), Marks.Kernel(), column.Part, null, SolvedMarks.Nowhere());

    // What cards compute for ranges: where each is, whether it has rows, and whether a row is the first of one.

    [Rule]
    static Facts<Binding> Owners(Table<FoldBody> all) =>
        from one in all.Rows
        where one.Of.Number == Fold.Ranges
        from rows in one.Of.Of.Solved.First
        from owner in rows.First
        from row in owner.First
        select new Binding(one.Of.Of.In, one.Body, new Moment(0, 0, 0), row, BoundAs.Row, null, Marks.Kernel(), new Label(Parameter.RowNumber, 0, 0));

    [Rule]
    static Facts<Reckoning> Ranges(Table<FoldBody> all) =>
        from one in all.Rows
        where one.Of.Number == Fold.Ranges
        from rows in one.Of.Of.Solved.First
        from range in rows.Second
        select new Reckoning(
            one.Of.Of.In, one.Body, Say.MarkOf(one.Of.Of.Solved.Number, 0, 0), Reckoned.Under, 0, SolvedMarks.Nowhere(), SolvedMarks.Nowhere(), range, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    static SaidLine LineOf(int number, int solved, int line) => number switch
    {
        Fold.Ranges => line == 1 ? Say.GiveAll(0) : Say.Nothing(),
        Fold.HasRows => line switch { 0 => Say.Get(Fold.Start(solved, 2), Say.Here), 1 => Say.Less(Say.Zero, 0), 2 => Say.Give(1), _ => Say.Nothing() },
        Fold.BeginsHere => line switch
        {
            0 => Say.Subtract(Say.Here, Say.One),
            1 => Say.IsRow(0),
            2 => Say.GetOrNothing(Fold.OwnerOf(solved), 0),
            3 => Say.Get(Fold.OwnerOf(solved), Say.Here),
            4 => Say.AreSame(2, 3),
            5 => Say.And(1, 4),
            6 => Say.If(5, Say.None, Say.Zero),
            7 => Say.Give(6),
            _ => Say.Nothing(),
        },
        _ => Say.Nothing(),
    };

    [Rule]
    static Facts<Reckoning> Reckons(Table<FoldBody> all) =>
        from one in all.Rows
        where one.Of.Number < Fold.Update
        from slot in one.Of.Of.In.Slots.Part(0, 8).Rows
        let n = one.Of.Of.Solved.Number
        let line = LineOf(one.Of.Number, n, slot.Number)
        where line.Word >= 0
        select new Reckoning(
            one.Of.Of.In, one.Body, Say.MarkOf(n, slot.Number, 0), (Reckoned)line.Word, line.Number, line.At, SolvedMarks.Nowhere(), null, Say.MarkOf(n, line.A, 0), Say.MarkOf(n, line.B, 0), Say.MarkOf(n, line.C, 0));

    [Rule]
    static Facts<Happens> Gives(Table<FoldBody> all) =>
        from one in all.Rows
        where one.Of.Number < Fold.Update
        from slot in one.Of.Of.In.Slots.Part(0, 8).Rows
        let n = one.Of.Of.Solved.Number
        let line = LineOf(one.Of.Number, n, slot.Number)
        where line.Word == -1
        select new Happens(one.Of.Of.In, one.Body, new Moment(0, 1, slot.Number), line.Do, line.Number, line.At, Say.MarkOf(n, line.A, 0), Marks.Kernel(), Marks.Kernel(), null, null, SolvedMarks.Nowhere());
}
