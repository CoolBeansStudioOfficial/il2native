namespace Canopy.Compiler.Rules;

// Which of the sides that steps look for rows of have the same rows in the same order, so that one set of lists serves them all.
//
// Two sides of one pipeline do if they look in the same relation, the very same one and not one that is written alike, by the same keys: equal
// expressions, in the same order. A side whose lists are met with others is also in an order. There it is enough that both go over one table by
// the same columns in the order of the same column, whatever the rows are called; if a key or the order is no column of that table's rows, the
// side has its lists to itself.

/// <summary>A side of a step, by its place among all.</summary>
/// <param name="Plan">The pipeline that it is in.</param>
/// <param name="Relation">A number that two sides have if they look in the same relation.</param>
/// <param name="Table">For a side whose lists are met: the table that it goes over, or -1 if it is no table's rows.</param>
/// <param name="Keys">How many keys it looks by.</param>
/// <param name="IsMet">Whether its lists are met with others, so that they are in an order.</param>
[Table] public readonly partial record struct SideSaid(int Place, int Plan, int Relation, int Table, int Keys, bool IsMet);

/// <summary>A key of a side, or for a met side also its order, which is after them.</summary>
/// <param name="Same">A number that two keys have if they are equal expressions.</param>
/// <param name="Column">For a side whose lists are met: a number for the column of its table's rows that the key is, or -1.</param>
/// <param name="IsLast">Whether it is the last of the side's.</param>
[Table] public readonly partial record struct SideKeySaid(Ref<SideSaid> Side, int Place, int Same, int Column, bool IsLast);

/// <summary>Numbers one after another, each list once.</summary>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct NumberList(Ref<NumberList>? Before, int Last);

/// <summary>What a side's keys are up to one of them: the expressions, or for a met side the columns.</summary>
[Fact(Combine.Any)] public readonly partial record struct KeysUpTo(Ref<SideSaid> Side, int Place, Ref<NumberList> List);

/// <summary>A side that has a key that is no column of its table's rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct LacksColumn(Ref<SideSaid> Side);

[Fact(Combine.Min)] public readonly partial record struct FirstWithKeys(int Plan, int Relation, Ref<NumberList> Keys, int Place);

[Fact(Combine.Min)] public readonly partial record struct FirstBare(int Plan, int Relation, int Place);

[Fact(Combine.Min)] public readonly partial record struct FirstByColumns(int Plan, int Table, Ref<NumberList> Columns, int Place);

/// <summary>The number of a side's rows: the place of the first side that has them.</summary>
[Fact(Combine.Only)] public readonly partial record struct NumberOfSide(Ref<SideSaid> Side, int Rows);

[Repeat(BoundedBy = "how many keys a side has")]
static class ListingKeys
{
    static int Said(Ref<SideKeySaid> key) => key.Side.IsMet ? key.Column : key.Same;

    [Rule] static Facts<NumberList> Firsts(Table<SideKeySaid> keys) => from key in keys.Rows where key.Place == 0 select new NumberList(null, Said(key));

    [Rule]
    static Facts<KeysUpTo> First(Table<SideKeySaid> keys, Table<NumberList> lists) =>
        from key in keys.Rows
        where key.Place == 0
        join list in lists.Rows on Said(key) equals list.Last
        where list.Before == null
        select new KeysUpTo(key.Side, 0, list);

    [Rule]
    static Facts<NumberList> Longer(Table<KeysUpTo> all, Table<SideKeySaid> keys) =>
        from one in all
        join key in keys.Rows on new { one.Side, Place = one.Place + 1 } equals new { key.Side, key.Place }
        select new NumberList(one.List, Said(key));

    [Rule]
    static Facts<KeysUpTo> Next(Table<KeysUpTo> all, Table<SideKeySaid> keys, Table<NumberList> lists) =>
        from one in all
        join key in keys.Rows on new { one.Side, Place = one.Place + 1 } equals new { key.Side, key.Place }
        join list in lists.Rows on new { Before = (Ref<NumberList>?)one.List, Last = Said(key) } equals new { list.Before, list.Last }
        select new KeysUpTo(key.Side, key.Place, list);
}

static class SidesAlike
{
    [Rule] static Facts<LacksColumn> Unnamed(Table<SideKeySaid> keys) => from key in keys.Rows where key.Column < 0 select new LacksColumn(key.Side);

    static bool IsNamed(Ref<SideSaid> side) => side.IsMet && side.Table >= 0 && !side.LacksColumn;

    [Rule]
    static Facts<FirstWithKeys> Alike(Table<KeysUpTo> all, Table<SideKeySaid> keys) =>
        from key in keys.Rows
        where key.IsLast && !key.Side.IsMet
        join one in all on new { key.Side, key.Place } equals new { one.Side, one.Place }
        select new FirstWithKeys(key.Side.Plan, key.Side.Relation, one.List, key.Side.Place);

    [Rule] static Facts<FirstBare> Bare(Table<SideSaid> sides) => from side in sides.Rows where side.Keys == 0 && !side.IsMet select new FirstBare(side.Plan, side.Relation, side.Place);

    [Rule]
    static Facts<FirstByColumns> Met(Table<KeysUpTo> all, Table<SideKeySaid> keys) =>
        from key in keys.Rows
        where key.IsLast && IsNamed(key.Side)
        join one in all on new { key.Side, key.Place } equals new { one.Side, one.Place }
        select new FirstByColumns(key.Side.Plan, key.Side.Table, one.List, key.Side.Place);

    [Rule]
    static Facts<NumberOfSide> ByKeys(Table<KeysUpTo> all, Table<SideKeySaid> keys, Table<FirstWithKeys> firsts) =>
        from key in keys.Rows
        where key.IsLast && !key.Side.IsMet
        join one in all on new { key.Side, key.Place } equals new { one.Side, one.Place }
        join first in firsts on new { key.Side.Plan, key.Side.Relation, Keys = one.List } equals new { first.Plan, first.Relation, first.Keys }
        select new NumberOfSide(key.Side, first.Place);

    [Rule]
    static Facts<NumberOfSide> ByNothing(Table<SideSaid> sides, Table<FirstBare> firsts) =>
        from side in sides.Rows
        where side.Keys == 0 && !side.IsMet
        join first in firsts on new { side.Plan, side.Relation } equals new { first.Plan, first.Relation }
        select new NumberOfSide(side, first.Place);

    [Rule]
    static Facts<NumberOfSide> ByColumns(Table<KeysUpTo> all, Table<SideKeySaid> keys, Table<FirstByColumns> firsts) =>
        from key in keys.Rows
        where key.IsLast && IsNamed(key.Side)
        join one in all on new { key.Side, key.Place } equals new { one.Side, one.Place }
        join first in firsts on new { key.Side.Plan, key.Side.Table, Columns = one.List } equals new { first.Plan, first.Table, first.Columns }
        select new NumberOfSide(key.Side, first.Place);

    [Rule] static Facts<NumberOfSide> Own(Table<SideSaid> sides) => from side in sides.Rows where side.IsMet && !IsNamed(side) select new NumberOfSide(side, side.Place);
}

[Pipeline(Inputs = [typeof(SideSaid), typeof(SideKeySaid)], Stages = [typeof(SideListing), typeof(SideGrouping)], Outputs = [typeof(NumberOfSide)])]
public static partial class SideNumbering;

[Stage(Reads = [typeof(SideSaid), typeof(SideKeySaid)], Rules = [typeof(ListingKeys)])]
public static class SideListing;

[Stage(Reads = [typeof(SideSaid), typeof(SideKeySaid), typeof(KeysUpTo)], Rules = [typeof(SidesAlike)])]
public static class SideGrouping;
