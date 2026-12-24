using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What the bodies of kernels do that finish tables. They go over what rules have made of a fact, or over what became of that.

/// <summary>A column of a fact whose rows are nested in rows of another one.</summary>
[Fact(Combine.Any)] public readonly partial record struct NestedColumn(Ref<Finishing> Of, int Column, Ref<Declared> In, bool IsOptional);

/// <summary>The last such column before one, and the last of all.</summary>
[Fact(Combine.Max)] public readonly partial record struct NestedBefore(Ref<NestedColumn> Of, int Column);

[Fact(Combine.Max)] public readonly partial record struct LastNested(Ref<Finishing> Of, int Column);

/// <summary>Finds what the nesting of rows comes from.</summary>
[Stage(Reads = [typeof(Partition), typeof(Finishing), typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Slot)])]
public static class NestingOfTables
{
    static Ref<Typed> Inner(Ref<Typed> type) => type.Form == TypeForm.Optional && type.Of is { } of ? of : type;

    [Rule]
    static Facts<NestedColumn> Columns(Table<Finishing> all) =>
        from one in all.Rows
        where one.Fact.Nesting > 0
        from field in one.Fact.Columns.Rows
        let type = Inner(field.Type)
        where type.Form == TypeForm.Ref
        from table in type.Declared
        where table.Nesting > 0
        select new NestedColumn(one, one.Fact.Columns.IndexOf(field) ?? 0, table, field.Type.Form == TypeForm.Optional);

    [Rule]
    static Facts<NestedBefore> Before(Table<NestedColumn> all) => from one in all.Rows join other in all.Rows on one.Of equals other.Of where other.Column < one.Column select new NestedBefore(one, other.Column);

    [Rule] static Facts<LastNested> Last(Table<NestedColumn> all) => from one in all.Rows select new LastNested(one.Of, one.Column);
}

[Stage(
    Reads = [
        typeof(Partition), typeof(Finishing), typeof(TableRunning), typeof(FactColumn), typeof(NestedColumn), typeof(NestedBefore), typeof(LastNested), typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Slot),
        typeof(Node), typeof(Inside), typeof(Owner), typeof(Together)])]
public static class TableTelling
{
    // What a body about a table computes. For a column that rows are nested in: how deep the row there is, one more than that, the same or
    // nothing if there is no row, and the most of all until then.

    const int Table = Marks.OfTable, Least = 1, Row = 2, Begin = 3, Size = 4, Next = 5, End = 6, IsMore = 7, Limit = 8, Left = 9, LeftWide = 10, First = 11, From = 12, FromWide = 13, Unknown = 14, Missing = 15, Many = 16, Told = 17, Zero = 18,
        One = 19, OfNested = 32, MostNested = 8;

    static Mark Of(int role) => new(Table, role);

    static Mark Nested(int column, int role) => new(Table, OfNested + MostNested * column + role);

    static Label Nowhere() => new(Parameter.RowNumber, 0, 0);

    static Label BodyOf(Ref<TableRunning> run) => Completing.BodyOf(run);

    static Label At(Ref<TableRunning> run, Parameter parameter, int number, int part) => Completing.At(run.Of, parameter, number, part);

    [Rule]
    static Facts<Reckoning> Numbers(Table<TableRunning> runs) =>
        from run in runs.Rows
        from slot in run.Of.In.Slots.Part(0, 2).Rows
        select new Reckoning(run.Of.In, BodyOf(run), Of(Zero + slot.Number), Reckoned.Number, slot.Number, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    // Places: what they begin with, what each row gives them, and what they have in the end.

    [Rule]
    static Facts<Happens> Begins(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveStart
        select new Happens(run.Of.In, BodyOf(run), new Moment(0, 0, 0), Happening.Give, 0, Nowhere(), Of(Zero), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    static bool HasValue(Ref<Declared> fact) => fact.Columns.Count > fact.Keys;

    [Rule]
    static Facts<Reckoning> Beginnings(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveStart && HasValue(run.Of.Fact)
        let combine = run.Of.Fact.Combine
        select new Reckoning(
            run.Of.In, BodyOf(run), Of(Least), combine == Combining.Sum ? Reckoned.WideNumber : Reckoned.Number, combine is Combining.Min or Combining.All ? -1 : 0, Nowhere(), Nowhere(), null, Marks.Kernel(), Marks.Kernel(),
            Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesBeginnings(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveStart && HasValue(run.Of.Fact)
        select new Happens(run.Of.In, BodyOf(run), new Moment(0, 0, 1), Happening.Give, 0, Nowhere(), Of(Least), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    static Label PartColumn(Ref<TableRunning> run, int column) => new(Parameter.PartColumn, Completing.PartOf(run.Of, run.Part), Labels.PartOf(column, 0));

    /// <summary>The row that a body reads something of, or gives something to.</summary>
    static Label RowIn(Ref<TableRunning> run) => run.Gives switch
    {
        Task.GiveToPlace => PartColumn(run, 0),
        Task.GiveTotals => At(run, Parameter.KeepIndex, Completing.Kept, 0),
        _ => At(run, run.Of.Way == FinishingWay.ScatteredSome ? Parameter.ScatterResult : Parameter.MergeIndex, Completing.MergedAll, 0),
    };

    [Rule]
    static Facts<Reckoning> Rows(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives is Task.GiveToPlace or Task.GiveTotals or Task.GiveInOrder
        select new Reckoning(run.Of.In, BodyOf(run), Of(Row), Reckoned.Column, 0, RowIn(run), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> Notes(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveToPlace && run.Of.Fact.Combine != Combining.Only
        select new Happens(
            run.Of.In, BodyOf(run), new Moment(0, 0, 0), Happening.Note, 0, new Label(Parameter.PlaceIsThere, run.Of.Fact.Number, 0), Of(Row), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> Changes(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveToPlace
        from field in run.Of.Fact.Columns.Part(run.Of.Fact.Keys, 1).Rows
        select new Happens(
            run.Of.In, BodyOf(run), new Moment(0, 1, 0), BodyTelling.ChangeBy(run.Of.Fact.Combine), 0, new Label(Parameter.PlaceValue, run.Of.Fact.Number, 1), Of(Row), Marks.Kernel(), Marks.Kernel(), null, field,
            PartColumn(run, run.Of.Fact.Keys));

    [Rule]
    static Facts<Happens> GivesTotals(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveTotals
        from field in run.Of.Fact.Columns.Part(run.Of.Fact.Keys, 1).Rows
        select new Happens(
            run.Of.In, BodyOf(run), new Moment(0, 0, 0), run.Of.Fact.Combine == Combining.Sum ? Happening.GiveTotal : Happening.GiveBest, 0, new Label(Parameter.PlaceValue, run.Of.Fact.Number, 1), Of(Row),
            Marks.Kernel(), Marks.Kernel(), null, field, Nowhere());

    // Words. On the CPU the row itself says where a fact goes that there is one of for each, and only its value is compared.

    static bool OrdersBy(Ref<Finishing> of, int column) =>
        of.Way == FinishingWay.ByRow && of.In.Target == Target.Cpu ? column >= of.Fact.Keys : of.Fact.Combine != Combining.Sum || column < of.Fact.Keys;

    [Rule]
    static Facts<Happens> GivesWords(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveWords
        from field in run.Of.Fact.Columns.Rows
        let column = run.Of.Fact.Columns.IndexOf(field) ?? 0
        where OrdersBy(run.Of, column)
        select new Happens(
            run.Of.In, BodyOf(run), new Moment(0, 0, column), Happening.GiveWords, 0, Nowhere(), Marks.Kernel(), Marks.Kernel(), Marks.Kernel(), null, field, Completing.ColumnOf(run.Of, Labels.PartOf(column, 0)));

    // How deep rows are nested.

    static Reckoned FormOfNested(int role) => role switch { 0 or 2 => role == 0 ? Reckoned.Column : Reckoned.ColumnOrNothing, 4 => Reckoned.Choice, _ => Reckoned.Operation };

    static Mark MostBefore(Ref<NestedColumn> one) => one.NestedBefore is { } before ? Nested(before, 5) : Of(Zero);

    /// <summary>For each such column: the row that one is nested in, whether there is one, how deep that is, one more, that or nothing, and the most until then.</summary>
    [Rule]
    static Facts<Reckoning> Depths(Table<TableRunning> runs, Table<NestedColumn> columns) =>
        from run in runs.Rows
        where run.Gives == Task.GiveDepth
        join one in columns.Rows on run.Of equals one.Of
        from slot in run.Of.In.Slots.Part(0, 6).Rows
        let role = slot.Number
        let column = one.Column
        select new Reckoning(
            run.Of.In, BodyOf(run), Nested(column, role), FormOfNested(role), (int)(role == 1 ? BinaryKind.GreaterOrEqual : role == 3 ? BinaryKind.Add : BinaryKind.Max),
            role == 0 ? Completing.ColumnOf(run.Of, Labels.PartOf(column, 0)) : new Label(Parameter.TableNesting, one.In.Number, 0), Nowhere(), null,
            role switch { 0 => Marks.Kernel(), 1 or 2 => Nested(column, 0), 3 => Nested(column, 2), 4 => Nested(column, 1), _ => MostBefore(one) },
            role switch { 1 => Of(Zero), 3 => Of(One), 4 => Nested(column, 3), 5 => Nested(column, one.IsOptional ? 4 : 3), _ => Marks.Kernel() }, role == 4 ? Of(Zero) : Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesDepth(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveDepth
        select new Happens(
            run.Of.In, BodyOf(run), new Moment(0, 0, 0), Happening.Give, 0, Nowhere(), run.Of.LastNested is { } last ? Nested(last, 5) : Of(Zero), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // Everything else is a few steps of its own.

    [Rule]
    static Facts<Reckoning> TooDeep(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.CountDeep
        from slot in run.Of.In.Slots.Part(IsMore, 3).Rows
        select new Reckoning(
            run.Of.In, BodyOf(run), Of(slot.Number), slot.Number == IsMore ? Reckoned.Operation : slot.Number == Limit ? Reckoned.Number : Reckoned.Column, slot.Number == IsMore ? (int)BinaryKind.Greater : run.Of.Fact.Nesting,
            At(run, Parameter.ApplyWrites, Completing.Deepened, 1),
            Nowhere(), null, slot.Number == IsMore ? Of(Left) : Marks.Kernel(), Of(Limit), Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesTooDeep(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.CountDeep
        select new Happens(run.Of.In, BodyOf(run), new Moment(0, 0, 0), Happening.Give, 0, Nowhere(), Of(IsMore), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    /// <summary>Where a set begins among all members, the place after it, where the next one begins, and how many are between.</summary>
    [Rule]
    static Facts<Reckoning> SizesOfSets(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives is Task.GiveSizes or Task.GiveLists
        from slot in run.Of.In.Slots.Part(Begin, 4).Rows
        select new Reckoning(
            run.Of.In, BodyOf(run), Of(slot.Number), slot.Number is Begin or End ? Reckoned.Column : Reckoned.Operation, (int)(slot.Number == Size ? BinaryKind.Subtract : BinaryKind.Add),
            At(run, Parameter.DivideStart, Completing.DividedSets, 0),
            Nowhere(), null, slot.Number == Size ? Of(End) : slot.Number == End ? Of(Next) : Marks.Kernel(), slot.Number == Size ? Of(Begin) : Of(One), Marks.Kernel());

    /// <summary>Whether that is more than the limit, the limit, how many are left, and that with 64 bits.</summary>
    [Rule]
    static Facts<Reckoning> SizesLeft(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveSizes
        from slot in run.Of.In.Slots.Part(IsMore, 4).Rows
        select new Reckoning(
            run.Of.In, BodyOf(run), Of(slot.Number), slot.Number switch { IsMore => Reckoned.Operation, Limit => Reckoned.Number, Left => Reckoned.Choice, _ => Reckoned.Wide }, slot.Number == IsMore ? (int)BinaryKind.Greater : run.Of.Fact.Limit,
            Nowhere(),
            Nowhere(), null, slot.Number switch { IsMore => Of(Size), Left => Of(IsMore), LeftWide => Of(Left), _ => Marks.Kernel() },
            slot.Number == IsMore ? Of(Limit) : slot.Number == Left ? Of(Zero) : Marks.Kernel(), slot.Number == Left ? Of(Size) : Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesSizes(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveSizes
        from slot in run.Of.In.Slots.Part(0, 3).Rows
        select new Happens(
            run.Of.In, BodyOf(run), new Moment(0, 0, slot.Number), Happening.Give, 0, Nowhere(), Of(slot.Number == 0 ? IsMore : slot.Number == 1 ? Left : LeftWide), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    /// <summary>
    /// The first member of a set and the row that has it, which says whose set it is. If sets have a limit, also where those begin that are left,
    /// whether the set is unknown, and then -1 in place of how many there are.
    /// </summary>
    static Reckoned FormOfList(int role) => role switch
    {
        FromWide => Reckoned.WideColumn, From => Reckoned.Narrow, Unknown => Reckoned.Flag, Missing => Reckoned.Number, Told => Reckoned.Choice, _ => Reckoned.Column,
    };

    static Label ColumnOfList(Ref<TableRunning> run, int role) => role switch
    {
        First => At(run, Parameter.PickRow, Completing.Picked, 0),
        Row => Completing.ColumnOf(run.Of, Labels.PartOf(0, 0)),
        FromWide => At(run, Parameter.RunningTotalBefore, Completing.BeforeSets, 0),
        _ => At(run, Parameter.ApplyWrites, Completing.Sized, role == Unknown ? 1 : 2),
    };

    static bool IsForLimit(int role) => role >= From;

    [Rule]
    static Facts<Reckoning> Lists(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveLists
        from slot in run.Of.In.Slots.Part(Row, Told - Row + 1).Rows
        let role = slot.Number
        where role == Row || role == First || (IsForLimit(role) && run.Of.Fact.Limit > 0)
        select new Reckoning(
            run.Of.In, BodyOf(run), Of(role), FormOfList(role), -1, ColumnOfList(run, role),
            Nowhere(), null, role switch { First => Of(Begin), Row => Of(First), From => Of(FromWide), Told => Of(Unknown), _ => Marks.Kernel() }, Of(Missing), Of(Many));

    [Rule]
    static Facts<Happens> GivesLists(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveLists
        from slot in run.Of.In.Slots.Part(0, 3).Rows
        let isLimited = run.Of.Fact.Limit > 0
        select new Happens(
            run.Of.In, BodyOf(run), new Moment(0, 0, slot.Number), Happening.Give, 0, Nowhere(), Of(slot.Number == 0 ? Row : slot.Number == 1 ? (isLimited ? From : Begin) : isLimited ? Told : Size), Marks.Kernel(),
            Marks.Kernel(), null, null, Nowhere());

    // Facts at the places that a table says which is still empty where there is none.

    [Rule]
    static Facts<Reckoning> IsThere(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveInOrder
        select new Reckoning(
            run.Of.In, BodyOf(run), Of(IsMore), Reckoned.Operation, (int)BinaryKind.GreaterOrEqual, Nowhere(),
            Nowhere(), null, Of(Row), Of(Zero), Marks.Kernel());

    [Rule]
    static Facts<Happens> RequiresFact(Table<TableRunning> runs) =>
        from run in runs.Rows
        where run.Gives == Task.GiveInOrder
        select new Happens(run.Of.In, BodyOf(run), new Moment(0, 0, 0), Happening.Require, 0, Nowhere(), Of(IsMore), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    static Mark ColumnMark(int part) => new(Marks.OfTableColumn, part);

    [Rule]
    static Facts<Reckoning> Parts(Table<TableRunning> runs, Table<FactColumn> columns) =>
        from run in runs.Rows
        where run.Gives == Task.GiveInOrder
        join column in columns.Rows on run.Of equals column.Of
        select new Reckoning(
            run.Of.In, BodyOf(run), ColumnMark(column.Part), Reckoned.Stored, 0,
            run.Of.Way == FinishingWay.ScatteredSome ? Completing.ColumnOf(run.Of, column.Part) : At(run, Parameter.MergeKnown, Completing.MergedAll, column.Part), Nowhere(), null, Of(Row), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> GivesParts(Table<TableRunning> runs, Table<FactColumn> columns) =>
        from run in runs.Rows
        where run.Gives == Task.GiveInOrder
        join column in columns.Rows on run.Of equals column.Of
        select new Happens(run.Of.In, BodyOf(run), new Moment(0, 1, column.Part), Happening.Give, 0, Nowhere(), ColumnMark(column.Part), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());
}
