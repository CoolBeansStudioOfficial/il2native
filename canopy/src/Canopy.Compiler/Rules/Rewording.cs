using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Before rules are solved: which of them go over the same rows, which facts have a name of their own for what each of their rules says, and
// what a rule over a fact's rows is over those of its maker. That is said in lines, as Equating says what a step is.

/// <summary>A rule in the general form.</summary>
/// <param name="Rows">The same number for rules whose rows are written the same but for the names of their variables.</param>
/// <param name="Whole">The place among the row variables of the one that goes through each row of a table once, or -1.</param>
/// <param name="Plain">Whether its condition is true.</param>
[Table] public readonly partial record struct Reached(Ref<Declared>? Makes, bool MadeOtherwise, Ref<Declared>? Scans, int Rows, int Variables, int Whole, bool Plain);

/// <summary>What kind of part of a rule, or what ends it, the latter with its condition or without one.</summary>
public enum PartShape { Named, Total, State, StateAnew, Tree, End, PlainEnd }

[Table] public readonly partial record struct ReachedPart(Ref<Reached> Of, int Place, PartShape Shape);

[Table] public readonly partial record struct PlaceInRows(int Number);

/// <summary>The first rule that makes a fact.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstReaching(Ref<Declared> Fact, Ref<Reached> Rule);

/// <summary>The first rule whose rows are written like these.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstOver(int Rows, Ref<Reached> Rule);

/// <summary>A name for what a rule says of a fact: its condition, or a column.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasPlace(Ref<Reached> Rule, int Column);

/// <summary>That the fact a rule goes over is made by another rule, which it can go over the rows of instead.</summary>
[Fact(Combine.Only)] public readonly partial record struct ReachesTo(Ref<Reached> Rule, Ref<Reached> Maker);

/// <summary>What the variable at a place in the rows of the first rule with them is.</summary>
public enum RowKind
{
    /// <summary>The one that goes through a table, the same for all that do.</summary>
    Table,

    /// <summary>One of the rows that are gone through outside.</summary>
    Outer,

    /// <summary>Its own.</summary>
    Own,
}

[Fact(Combine.Only)] public readonly partial record struct RowKindAt(Ref<Reached> Rule, int Number, RowKind Kind);

/// <summary>The number of an outer variable among all.</summary>
[Fact(Combine.Only)] public readonly partial record struct OuterPlace(Ref<Reached> Rule, int Number, int Place);

[Fact(Combine.Any)] public readonly partial record struct LineAt(Ref<ReachedPart> Part, int Number);

/// <summary>A line of what a part of a rule over a fact's rows becomes.</summary>
[Fact(Combine.Any)] public readonly partial record struct Reworded(Ref<ReachedPart> Part, int Number, Does Does, int A, int B, int C, int D);

[Stage(Reads = [typeof(Reached), typeof(ReachedPart), typeof(PlaceInRows), typeof(Declared), typeof(Typed), typeof(Field)], Rules = [typeof(Spelling)])]
public static class Rewording
{
    internal static bool IsAboutRow(Ref<Declared> fact) => fact.Combine != Combining.Union && fact.Keys == 1 && fact.Columns.At(0) is { } key && key.Type.Form == TypeForm.Ref;

    static Sentence Of(Does does, int a, int b, int c, int d) => new(does, -2, -1, a, b, c, d);

    static Sentence Just(Does does) => Of(does, 0, 0, 0, 0);

    static Sentence One(Does does, int a) => Of(does, a, 0, 0, 0);

    static Sentence Two(Does does, int a, int b) => Of(does, a, b, 0, 0);

    static Sentence Property(int number) => One(Does.Property, number);

    internal static int LengthOf(PartShape shape) => shape switch
    {
        PartShape.Named => 4,
        PartShape.Total => 7,
        PartShape.State or PartShape.StateAnew => 9,
        PartShape.Tree => 1,
        PartShape.End => 6,
        _ => 3,
    };

    // A row that gives no fact leaves everything that is carried as it was. What a part has is a property of it by its number.
    internal static Sentence SentenceOf(PartShape shape, int number) => shape switch
    {
        PartShape.Named => number switch { 0 => Property(0), 1 => Property(1), 2 => One(Does.Over, 1), _ => Two(Does.Name, 0, 2) },
        PartShape.Total => number switch
        {
            0 => Property(0), 1 => Property(1), 2 => One(Does.Over, 1), 3 => One(Does.Number, 0), 4 => Just(Does.Made), 5 => Of(Does.ChooseAs, 4, 2, 3, 0),
            _ => Two(Does.Total, 0, 5),
        },
        PartShape.State or PartShape.StateAnew => number switch
        {
            0 => Property(0), 1 => Property(1), 2 => Property(2), 3 => Property(3), 4 => One(Does.Over, 2), 5 => One(Does.Over, 3), 6 => Just(Does.Made),
            7 => Of(Does.ChooseAs, 6, 5, 0, 0),
            _ => Of(shape == PartShape.StateAnew ? Does.StateAnew : Does.State, 0, 1, 4, 7),
        },
        PartShape.Tree => Just(Does.Keep),
        PartShape.End => number switch { 0 => Just(Does.Made), 1 => Just(Does.Test), 2 => One(Does.Over, 1), 3 => Two(Does.And, 0, 2), 4 => One(Does.Condition, 3), _ => Just(Does.Results) },
        _ => number switch { 0 => Just(Does.Made), 1 => One(Does.Condition, 0), _ => Just(Does.Results) },
    };

    /// <summary>More than the lines of any part.</summary>
    internal const int Most = 16;

    [Rule] static Facts<FirstReaching> Makers(Table<Reached> all) => from one in all.Rows from fact in one.Makes where !one.MadeOtherwise select new FirstReaching(fact, one);

    [Rule] static Facts<FirstOver> Over(Table<Reached> all) => from one in all.Rows select new FirstOver(one.Rows, one);

    // A fact that has one row of the fact for each key: what its rules say of it has names of its own.
    [Rule]
    static Facts<HasPlace> Conditions(Table<Reached> all) =>
        from one in all.Rows from fact in one.Makes where !one.MadeOtherwise && IsAboutRow(fact) select new HasPlace(one, -1);

    [Rule]
    static Facts<HasPlace> Values(Table<Reached> all) =>
        from one in all.Rows from fact in one.Makes where !one.MadeOtherwise && IsAboutRow(fact) && fact.Keys < fact.Columns.Count select new HasPlace(one, fact.Keys);

    [Rule] static Facts<ReachesTo> ToMaker(Table<Reached> all) => from one in all.Rows from fact in one.Scans from maker in fact.FirstReaching select new ReachesTo(one, maker);

    [Rule]
    static Facts<RowKindAt> Rows(Table<Reached> all, Table<PlaceInRows> places, Table<FirstOver> firsts) =>
        from one in all.Rows
        join first in firsts on one.Rows equals first.Rows
        join place in places.Rows on 0 equals 0
        where first.Rule == one && place.Number < one.Variables
        select new RowKindAt(one, place.Number, place.Number == one.Whole ? RowKind.Table : place.Number < one.Variables - 1 ? RowKind.Outer : RowKind.Own);

    [Rule]
    static Facts<OuterPlace> Outer(Table<RowKindAt> all) =>
        from one in (from row in all where row.Kind == RowKind.Outer orderby row.Rule, row.Number select row).Number() select new OuterPlace(one.Row.Rule, one.Row.Number, one.Position);

    [Rule] static Facts<Reworded> Words(Table<LineAt> all) => from one in all
        select new Reworded(one.Part, one.Number, SentenceOf(one.Part.Shape, one.Number).Does, SentenceOf(one.Part.Shape, one.Number).A, SentenceOf(one.Part.Shape, one.Number).B,
            SentenceOf(one.Part.Shape, one.Number).C, SentenceOf(one.Part.Shape, one.Number).D);
}

[Repeat(BoundedBy = "how many lines a part has")]
static class Spelling
{
    [Rule] static Facts<LineAt> First(Table<ReachedPart> all) => from one in all.Rows select new LineAt(one, 0);

    [Rule] static Facts<LineAt> Next(Table<LineAt> all) => from one in all where one.Number < Rewording.Most && one.Number + 1 < Rewording.LengthOf(one.Part.Shape) select new LineAt(one.Part, one.Number + 1);
}

[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(byte), typeof(Reached), typeof(ReachedPart), typeof(PlaceInRows)],
    Stages = [typeof(Rewording)],
    Outputs = [typeof(HasPlace), typeof(ReachesTo), typeof(RowKindAt), typeof(OuterPlace), typeof(Reworded), typeof(FirstOver)])]
public static partial class LawRewording;
