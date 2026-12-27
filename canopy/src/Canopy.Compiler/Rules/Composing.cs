using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Joins whose results leave out what rows were joined by: x and z are a pair if some y is with both. Many y can lead to one pair, so going over
// all rows that meet may take far longer than there are pairs. Where each side says one column of a set, what both sides say goes to one command,
// which finds all that one x leads to together. That each side has its own column follows from the variables that the columns use. A side whose
// keys are all that tell its rows apart meets each row of the other side once at most, so there is nothing to gain. Neither is there where x or z is
// the row itself of a side: a row has one y, so no two of them lead from it to anything.

/// <summary>That a column of an output uses a variable of one side of the join that its rows come from.</summary>
[Fact(Combine.Any)] public readonly partial record struct ColumnFrom(Ref<Node> Output, int Column, int Side);

/// <summary>That a column of an output uses both sides, or that it cannot be known from one.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsMixed(Ref<Node> Output);

/// <summary>That a key of one side of a join is one of the columns that tell the rows of its table apart.</summary>
[Fact(Combine.Any)] public readonly partial record struct KeyOfRows(Ref<Node> Join, int Side, int Column);

/// <summary>How many of them one side has, of those of its table.</summary>
[Fact(Combine.Sum)] public readonly partial record struct KeysOfRows(Ref<Node> Join, int Side, int Number);

/// <summary>That each key finds at most one row of one side.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasSingleSide(Ref<Node> Join);

/// <summary>That a column of an output is the row of a side of the join that its rows come from.</summary>
[Fact(Combine.Any)] public readonly partial record struct SaysRow(Ref<Node> Output);

/// <summary>The side of the join that what a pair adds to its total comes from. If it comes from none, it is a number that is the same for all.</summary>
[Fact(Combine.Min)] public readonly partial record struct AmountSide(Ref<Node> Output, int Side);

/// <summary>That it comes from both.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsMixedAmount(Ref<Node> Output);

/// <summary>That it is a product, and that one of its two factors uses a variable of a side.</summary>
[Fact(Combine.Any)] public readonly partial record struct FactorFrom(Ref<Node> Output, int Factor, int Side);

/// <summary>That one of them uses both sides.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasMixedFactor(Ref<Node> Output);

/// <summary>That its factors use one side each, and which of them the first uses. Then each side says its own.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstFactorSide(Ref<Node> Output, int Side);

/// <summary>That a rule is divided in this way.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsComposed(Ref<DividedRule> Rule);

/// <summary>That the table of a fact is what one such rule makes: its pairs come once each and in their order, so nothing has to be sorted, divided or taken.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsComposedInOrder(Ref<FactIn> Fact);

/// <summary>The same, for what is said of a rule in whatever step it is.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsPaired(Ref<OwnerIn> Rule);

/// <summary>That another step looks for rows in the buckets that this one makes.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsGivenOn(Ref<Node> User);

[Stage(Reads = [
    typeof(Partition), typeof(DividedRule), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot), typeof(UsesVariable),
    typeof(Has), typeof(HasOneWord), typeof(OwnerIn), typeof(FactIn)])]
public static class Pairing
{
    [Rule]
    static Facts<ColumnFrom> Columns(Table<Owner> owners, Table<Inside> columns, Table<Inside> sides) =>
        from owner in owners.Rows
        where owner.Kind == OwnerKind.Rule
        from output in owner.Root.Second
        where output.Kind == NodeKind.Emit
        from rows in owner.Root.First
        where rows.Kind == NodeKind.Join
        join column in columns.Rows on output equals column.Of
        join side in sides.Rows on rows equals side.Of
        where side.Role <= 1
        from variable in column.Part.UsesVariable
        from known in side.Part.Has
        where known == variable
        select new ColumnFrom(output, column.Place, side.Role);

    [Rule]
    static Facts<IsMixed> Mixed(Table<ColumnFrom> all, Table<ColumnFrom> others) =>
        from one in all join other in others on new { one.Output, one.Column } equals new { other.Output, other.Column } where one.Side != other.Side && one.Column != TotalAt select new IsMixed(one.Output);

    /// <summary>The place of the total among the columns of a fact about pairs.</summary>
    internal const int TotalAt = 2;

    [Rule] static Facts<AmountSide> Amounts(Table<ColumnFrom> all) => from one in all where one.Column == TotalAt select new AmountSide(one.Output, one.Side);

    [Rule]
    static Facts<IsMixedAmount> MixedAmounts(Table<ColumnFrom> all) => from one in all where one.Column == TotalAt && one.Output.AmountSide != one.Side select new IsMixedAmount(one.Output);

    [Rule]
    static Facts<FactorFrom> Factors(Table<IsMixedAmount> outputs, Table<Inside> columns, Table<Inside> factors, Table<Inside> sides) =>
        from one in outputs
        join column in columns.Rows on new { Of = one.Output, Place = TotalAt } equals new { column.Of, column.Place }
        where column.Part.Kind == NodeKind.Binary && column.Part.Operator == (int)BinaryKind.Multiply
        join factor in factors.Rows on column.Part equals factor.Of
        where factor.Part.Type == column.Part.Type
        from rows in one.Output.Owner.Root.First
        join side in sides.Rows on rows equals side.Of
        where side.Role <= 1
        from variable in factor.Part.UsesVariable
        from known in side.Part.Has
        where known == variable
        select new FactorFrom(one.Output, factor.Role, side.Role);

    [Rule]
    static Facts<HasMixedFactor> MixedFactors(Table<FactorFrom> all, Table<FactorFrom> others) =>
        from one in all join other in others on new { one.Output, one.Factor } equals new { other.Output, other.Factor } where one.Side != other.Side select new HasMixedFactor(one.Output);

    [Rule]
    static Facts<FirstFactorSide> Products(Table<FactorFrom> all, Table<FactorFrom> others) =>
        from one in all
        where one.Factor == 0 && !one.Output.HasMixedFactor
        join other in others on one.Output equals other.Output
        where other.Factor == 1 && other.Side != one.Side
        select new FirstFactorSide(one.Output, one.Side);

    /// <summary>What a side says of the amounts: nothing, all of it, or the first or the second factor.</summary>
    internal static int AmountOf(Ref<Node> output, int side, int column) =>
        output.FirstFactorSide is { } first ? (first == side ? 2 : 3) : output.AmountSide is { } from ? (from == side ? 1 : 0) : column == 0 ? 1 : 0;

    static int ColumnsThatTell(Ref<Declared> table) => table.Combine == Combining.Union ? table.Columns.Count : table.Keys;

    // Where each key of one side finds one row at most, no more rows meet than the other side has: going over them all is never much to do.
    [Rule]
    static Facts<KeyOfRows> Telling(Table<Inside> sides, Table<Inside> keys) =>
        from side in sides.Rows
        where side.Of.Kind == NodeKind.Join && side.Role <= 1
        let scan = side.Part.Kind == NodeKind.Filter ? side.Part.First : side.Part
        from rows in scan
        where rows.Kind == NodeKind.Scan
        from table in rows.Declared
        where table.IsFact
        join key in keys.Rows on new { side.Of, Role = side.Role + 2 } equals new { key.Of, key.Role }
        where key.Part.Kind == NodeKind.ColumnOf && key.Part.First == rows.First
        from field in table.Columns.Rows
        where field.Name == key.Part.Name && (table.Columns.IndexOf(field) ?? 0) < ColumnsThatTell(table)
        select new KeyOfRows(side.Of, side.Role, table.Columns.IndexOf(field) ?? 0);

    [Rule] static Facts<KeysOfRows> Told(Table<KeyOfRows> all) => from one in all group one by new { one.Join, one.Side } into keys select new KeysOfRows(keys.Key.Join, keys.Key.Side, keys.Count());

    [Rule]
    static Facts<HasSingleSide> Single(Table<KeysOfRows> all, Table<Inside> sides) =>
        from one in all
        join side in sides.Rows on new { Of = one.Join, Role = one.Side } equals new { side.Of, side.Role }
        let scan = side.Part.Kind == NodeKind.Filter ? side.Part.First : side.Part
        from rows in scan
        from table in rows.Declared
        where one.Number == ColumnsThatTell(table)
        select new HasSingleSide(one.Join);

    [Rule]
    static Facts<SaysRow> Rows(Table<ColumnFrom> all, Table<Inside> columns, Table<Inside> sides) =>
        from one in all
        from rows in one.Output.Owner.Root.First
        where rows.Kind == NodeKind.Join
        join side in sides.Rows on new { Of = rows, Role = one.Side } equals new { side.Of, side.Role }
        let scan = side.Part.Kind == NodeKind.Filter ? side.Part.First : side.Part
        from given in scan
        where given.Kind == NodeKind.Scan
        join column in columns.Rows on new { Of = one.Output, Place = one.Column } equals new { column.Of, column.Place }
        where given.First == column.Part
        select new SaysRow(one.Output);

    /// <summary>Whether a fact has a total for each pair of what it is about.</summary>
    internal static bool HasTotal(Ref<Declared> fact) =>
        fact.Combine == Combining.Sum && fact.Columns.Count == 3 && fact.Columns.At(TotalAt) is { } total && total.Type.Form == TypeForm.Primitive
        && total.Type.Primitive is Primitive.I32 or Primitive.U32 or Primitive.I64 or Primitive.U64;

    /// <summary>How what is added to a total is stored. The total itself has 64 bits, as that of every fact.</summary>
    internal static Stored StoredFor(Ref<Declared> fact) => fact.Columns.At(TotalAt) is { } total && total.Type.Primitive is Primitive.I64 or Primitive.U64 ? Stored.Wide : Stored.Narrow;

    static bool IsPair(Ref<Declared> fact) =>
        (HasTotal(fact) || (fact.Combine == Combining.Any && fact.Columns.Count == 2)) && fact.Nesting == 0 && fact.Keys == 2
        && fact.Columns.At(0) is { } first && first.Type.HasOneWord && fact.Columns.At(1) is { } second && second.Type.HasOneWord;

    [Rule]
    static Facts<IsComposed> Pairs(Table<DividedRule> rules, Table<ColumnFrom> firsts, Table<ColumnFrom> seconds) =>
        from one in rules.Rows
        where one.In.Target == Target.Cpu && one.In.IsSolved && one.In.IsMerged && !one.GoesToPlaces
        from rows in one.Rule.Root.First
        where !rows.HasSingleSide && !MetJoins.Meets(rows)
        from output in one.Rule.Root.Second
        where !output.IsMixed && !output.SaysRow && (!output.IsMixedAmount || output.FirstFactorSide is not null)
        from fact in output.Declared
        where IsPair(fact)
        join first in firsts on new { Output = output, Column = 0 } equals new { first.Output, first.Column }
        join second in seconds on new { Output = output, Column = 1 } equals new { second.Output, second.Column }
        where first.Side != second.Side
        select new IsComposed(one);

    /// <summary>Whether a type is a row or a number, and no struct around one.</summary>
    static bool IsBare(Ref<Typed> type) => type.Form == TypeForm.Ref || type.Fields.Count == 0;

    internal static bool IsSigned(Ref<Typed> type) => type.Form != TypeForm.Ref && type.Fields.Count == 0 && type.Primitive is Primitive.I8 or Primitive.I16 or Primitive.I32;

    static bool AreBare(Ref<Declared> fact) => fact.Columns.At(0) is { } first && IsBare(first.Type) && fact.Columns.At(1) is { } second && IsBare(second.Type);

    // The command gives pairs in the order of such numbers, with or without a sign, which is that of the fact.
    [Rule]
    static Facts<IsComposedInOrder> InOrder(Table<DividedRule> rules, Table<FactIn> facts) =>
        from one in rules.Rows
        where one.IsComposed
        from output in one.Rule.Root.Second
        join fact in facts.Rows on new { one.In, Fact = output.Declared } equals new { fact.In, Fact = (Ref<Declared>?)fact.Fact }
        where fact.Way == FinishingWay.Sorted && !fact.IsRead && fact.HasTable && fact.Fact.Limit == 0 && AreBare(fact.Fact)
        select new IsComposedInOrder(fact);

    [Rule]
    static Facts<IsPaired> Paired(Table<DividedRule> rules, Table<OwnerIn> owners) =>
        from one in rules.Rows where one.IsComposed join owner in owners.Rows on new { one.In, one.Step, one.Rule } equals new { owner.In, owner.Step, owner.Rule } select new IsPaired(owner);
}

/// <summary>What stores what a side of a composed join says.</summary>
/// <param name="Place">The place of its command.</param>
/// <param name="Rows">How many rows it goes over: those of <paramref name="From"/>, which is what the route of the side begins with or the rows themselves.</param>
/// <param name="Column">Which column of the output the side says.</param>
/// <param name="IsTotal">Whether each pair has a total.</param>
/// <param name="Amount">What this side says of what is added to it, see <see cref="Pairing.AmountOf"/>.</param>
/// <param name="AmountAs">How that is stored.</param>
[Fact(Combine.Any)] public readonly partial record struct PairSide(
    Ref<DividedRule> Rule, Ref<Node> Output, Ref<Node> Join, int Place, CommandKind Do, Ref<Node>? Route, Ref<Node> From, int Column, int Side, bool IsTotal, int Amount, Stored AmountAs);

[Stage(Reads = [
    typeof(Partition), typeof(DividedRule), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot), typeof(RouteOf), typeof(RouteFrom),
    typeof(LastOver), typeof(LeavesOut), typeof(ColumnFrom), typeof(AmountSide), typeof(FirstFactorSide), typeof(IsComposed), typeof(Seek), typeof(WordsOfSide)])]
public static class Composing
{
    // The numbers of the commands for an output, after those that others have for it.
    const int SideBy = 10, ComposedBy = 12;

    static Time TimeOf(Ref<PairSide> side) => new(side.Rule.Step, Times.Of(side.Output.Number, ComposedBy), 0);

    /// <summary>The rows of the right side are stored already if a step of theirs goes over others.</summary>
    static bool IsStored(Ref<Node> relation, int side) => side == 1 && relation.LastOver is not null;

    static CommandKind KindOf(Ref<Node> relation, int side) => !IsStored(relation, side) && (relation.LeavesOut || relation.LastOver is not null) ? CommandKind.Produce : CommandKind.Apply;

    [Rule]
    static Facts<PairSide> Sides(Table<DividedRule> rules, Table<ColumnFrom> columns, Table<Inside> sides) =>
        from one in rules.Rows
        where one.IsComposed
        from output in one.Rule.Root.Second
        from rows in one.Rule.Root.First
        from fact in output.Declared
        join column in columns on output equals column.Output
        where column.Column < 2
        join side in sides.Rows on new { Of = rows, Role = column.Side } equals new { side.Of, side.Role }
        from first in side.Part.RouteFrom
        let isStored = IsStored(side.Part, side.Role)
        let isTotal = Pairing.HasTotal(fact)
        select new PairSide(
            one, output, rows, Times.Of(output.Number, SideBy + side.Role), KindOf(side.Part, side.Role), isStored ? null : Shaping.RouteOrNone(side.Part), isStored ? side.Part : first, column.Column, side.Role, isTotal,
            isTotal ? Pairing.AmountOf(output, side.Role, column.Column) : 0, Pairing.StoredFor(fact));

    [Rule]
    static Facts<Running> Runs(Table<PairSide> sides) =>
        from side in sides.Rows
        select new Running(
            side.Rule.In, new Time(side.Rule.Step, side.Place, 0), 0, side.Do, Routing.FormOf(side.Do), Routing.BodyAt(side.Place), Labels.RowsOf(side.From), null, side.Route, side.From, Purpose.Pairs, side.Join,
            16 * side.Output.Number + 4 * side.Amount + 2 * side.Column + side.Side);

    /// <summary>What a side stores: the words of the key, and then its column.</summary>
    [Rule]
    static Facts<Argument> SidesWritten(Table<PairSide> sides, Table<Seek> keys) =>
        from side in sides.Rows
        join key in keys.Rows on new { User = side.Join, Number = 0 } equals new { key.User, key.Number }
        from slot in side.Rule.In.Slots.Part(1, (int)key.WordsOfSide + 1).Rows
        select new Argument(side.Rule.In, new Time(side.Rule.Step, side.Place, 0), Routing.WritesOf(side.Do), 0, 0, slot.Number, Hand.NewColumn(Stored.Narrow), null);

    /// <summary>And last what is added to the totals of its pairs.</summary>
    [Rule]
    static Facts<Argument> AmountsWritten(Table<PairSide> sides, Table<Seek> keys) =>
        from side in sides.Rows
        where side.Amount != 0
        join key in keys.Rows on new { User = side.Join, Number = 0 } equals new { key.User, key.Number }
        select new Argument(side.Rule.In, new Time(side.Rule.Step, side.Place, 0), Routing.WritesOf(side.Do), 0, 0, (int)key.WordsOfSide + 2, Hand.NewColumn(side.AmountAs), null);

    [Rule]
    static Facts<Argument> AmountsComposed(Table<PairSide> sides, Table<Seek> keys) =>
        from side in sides.Rows
        join key in keys.Rows on new { User = side.Join, Number = 0 } equals new { key.User, key.Number }
        select new Argument(
            side.Rule.In, TimeOf(side), side.Column == 0 ? Parameter.ComposeFromAmount : Parameter.ComposeToAmount, 0, 0, 0,
            side.Amount != 0 ? Hand.Column(new Label(Routing.WritesOf(side.Do), side.Place, (int)key.WordsOfSide + 2)) : Hand.Number(-1), null);

    [Rule]
    static Facts<Argument> Each(Table<PairSide> sides) => from side in sides.Rows where side.Column == 0 select new Argument(side.Rule.In, TimeOf(side), Parameter.ComposeEach, 0, 0, 0, Hand.Number(1), null);

    [Rule]
    static Facts<Argument> Signs(Table<PairSide> sides) =>
        from side in sides.Rows
        from fact in side.Output.Declared
        from column in fact.Columns.At(side.Column)
        select new Argument(
            side.Rule.In, TimeOf(side), side.Column == 0 ? Parameter.ComposeIsFromSigned : Parameter.ComposeIsToSigned, 0, 0, 0, Hand.Flag(Pairing.IsSigned(column.Type)), null);

    static Parameter ParameterOf(Ref<PairSide> side, int number) => (side.Column == 0 ? Parameter.ComposeFromWords : Parameter.ComposeToWords) + number;

    [Rule]
    static Facts<Argument> KeysComposed(Table<PairSide> sides, Table<Seek> keys) =>
        from side in sides.Rows
        join key in keys.Rows on new { User = side.Join, Number = 0 } equals new { key.User, key.Number }
        from slot in side.Rule.In.Slots.Part(1, (int)key.WordsOfSide + 1).Rows
        let isKey = slot.Number <= (int)key.WordsOfSide
        select new Argument(
            side.Rule.In, TimeOf(side), ParameterOf(side, isKey ? 0 : 1), 0, 0, isKey ? slot.Number : 0, Hand.Column(new Label(Routing.WritesOf(side.Do), side.Place, slot.Number)), null);

    [Rule]
    static Facts<Argument> RowsComposed(Table<PairSide> sides) =>
        from side in sides.Rows
        select new Argument(
            side.Rule.In, TimeOf(side), ParameterOf(side, 2), 0, 0, 0, Hand.Count(side.Do == CommandKind.Apply ? Labels.RowsOf(side.From) : new Label(Parameter.ProduceMade, side.Place, 0)), null);

    [Rule]
    static Facts<Command> Commands(Table<PairSide> sides) => from side in sides.Rows where side.Column == 0 select new Command(side.Rule.In, TimeOf(side), CommandKind.Compose, side.Rule.Rule);

    [Rule]
    static Facts<Argument> Counted(Table<PairSide> sides) => from side in sides.Rows where side.Column == 0 select new Argument(side.Rule.In, TimeOf(side), Parameter.ComposeMade, 0, 0, 0, Hand.NewCount(), null);

    [Rule]
    static Facts<Argument> Written(Table<PairSide> sides) =>
        from side in sides.Rows
        select new Argument(side.Rule.In, TimeOf(side), Parameter.ComposeWrites, 0, 0, Labels.PartOf(side.Column, 0), Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Argument> TotalWritten(Table<PairSide> sides) =>
        from side in sides.Rows
        where side.Column == 0 && side.IsTotal
        select new Argument(side.Rule.In, TimeOf(side), Parameter.ComposeWrites, 0, 0, Labels.PartOf(Pairing.TotalAt, 0), Hand.NewColumn(Stored.Wide), null);

    [Rule]
    static Facts<MadeFacts> Made(Table<PairSide> sides) =>
        from side in sides.Rows
        where side.Column == 0
        let place = Times.Of(side.Output.Number, ComposedBy)
        select new MadeFacts(side.Rule.In, TimeOf(side), side.Output, new Label(Parameter.ComposeMade, place, 0), new Label(Parameter.ComposeWrites, place, 0), false);
}
