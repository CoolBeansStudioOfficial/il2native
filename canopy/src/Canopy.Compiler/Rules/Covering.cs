using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Which steps go through a table along the ranges that cover it, which variable goes through each row of a table once and in order, and
// in what order a rule goes over what another one makes a fact from.

/// <summary>The rows of a step in the general form, in the order of the steps.</summary>
/// <param name="Scanned">The table whose rows they are, if they are all of one.</param>
/// <param name="Owner">
/// The table of which each row gives a range that they are, with the column that the range is in and the table it is in, if they are that.
/// </param>
[Table] public readonly partial record struct RowsOfStep(Ref<Declared>? Scanned, Ref<Declared>? Owner, Ref<Name>? Column, Ref<Declared>? Range);

/// <summary>A column of ranges that rules had better go through a table along.</summary>
[Table] public readonly partial record struct GivenTiling(Ref<Declared> Owner, Ref<Name> Column, Ref<Declared> Table);

[Fact(Combine.Min)] public readonly partial record struct FirstTiling(Ref<Declared> Table, Ref<GivenTiling> Tiling);

/// <summary>A step that goes through its table along ranges.</summary>
[Fact(Combine.Only)] public readonly partial record struct TiledAlong(Ref<RowsOfStep> Step, Ref<GivenTiling> Tiling);

/// <summary>The place among the row variables of the one that goes through each row of a table once and in order, after tiling.</summary>
[Fact(Combine.Only)] public readonly partial record struct WholeAt(Ref<RowsOfStep> Step, int Variable, Ref<Declared> Table);

/// <summary>What one rule makes a fact from: how many parts name a value, how many columns, and whether its condition is true.</summary>
[Table] public readonly partial record struct MadeBy(int Parts, int Columns, bool Plain);

[Table] public readonly partial record struct StepPlace(int Number);

/// <summary>What a rule that goes over the fact goes through instead, one after another.</summary>
public enum AroundKind { Let, Filter, Column }

/// <param name="Number">Which part or column.</param>
[Fact(Combine.Any)] public readonly partial record struct Around(Ref<MadeBy> Of, int Place, AroundKind Kind, int Number);

[Stage(Reads = [typeof(RowsOfStep), typeof(GivenTiling), typeof(MadeBy), typeof(StepPlace)])]
public static class Covering
{
    [Rule] static Facts<FirstTiling> Tilings(Table<GivenTiling> all) => from one in all.Rows select new FirstTiling(one.Table, one);

    [Rule] static Facts<TiledAlong> Tiled(Table<RowsOfStep> all) => from step in all.Rows from table in step.Scanned from tiling in table.FirstTiling select new TiledAlong(step, tiling);

    [Rule]
    static Facts<WholeAt> Scanned(Table<RowsOfStep> all) => from step in all.Rows from table in step.Scanned where step.TiledAlong is null select new WholeAt(step, 0, table);

    // The rows of a range are the variable after those of the table that the ranges are in.
    [Rule]
    static Facts<WholeAt> AlongTiling(Table<TiledAlong> all) => from one in all select new WholeAt(one.Step, 1, one.Tiling.Table);

    [Rule]
    static Facts<WholeAt> AlongRanges(Table<RowsOfStep> all, Table<GivenTiling> tilings) =>
        from step in all.Rows
        from owner in step.Owner from column in step.Column from range in step.Range
        join one in tilings.Rows on new { Owner = owner, Column = column, Table = range } equals new { one.Owner, one.Column, one.Table }
        select new WholeAt(step, 1, range);

    [Rule]
    static Facts<Around> Lets(Table<MadeBy> all, Table<StepPlace> places) =>
        from one in all.Rows join place in places.Rows on 0 equals 0 where place.Number < one.Parts select new Around(one, place.Number, AroundKind.Let, place.Number);

    [Rule] static Facts<Around> Filters(Table<MadeBy> all) => from one in all.Rows where !one.Plain select new Around(one, one.Parts, AroundKind.Filter, 0);

    [Rule]
    static Facts<Around> Columns(Table<MadeBy> all, Table<StepPlace> places) =>
        from one in all.Rows join place in places.Rows on 0 equals 0 where place.Number < one.Columns select new Around(one, one.Parts + 1 + place.Number, AroundKind.Column, place.Number);
}

/// <summary>Finds what steps go through tables along.</summary>
[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(byte), typeof(RowsOfStep), typeof(GivenTiling), typeof(MadeBy), typeof(StepPlace)],
    Stages = [typeof(Covering)],
    Outputs = [typeof(TiledAlong), typeof(WholeAt), typeof(Around)])]
public static partial class StepCovering;
