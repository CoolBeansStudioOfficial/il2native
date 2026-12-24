using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Reading;

// Which totals of a group are the same one: they combine alike, and what they combine reads alike.

/// <summary>Two things that are to be compared, part by part.</summary>
[Fact(Combine.Any)] public readonly partial record struct Compared(Ref<Made> One, Ref<Made> Other);

/// <summary>What something reads unlike.</summary>
[Fact(Combine.Union)] public readonly partial record struct Differs(Ref<Made> One, Ref<Made> Other);

/// <summary>The things that have a part where one has this one.</summary>
[Fact(Combine.Union)] public readonly partial record struct PartnerOf(Ref<Holds> Part, Ref<Made> Other);

/// <summary>Two totals of one group that combine alike, and what each combines.</summary>
[Fact(Combine.Any)] public readonly partial record struct TotalPair(Ref<Made> Total, Ref<Made> Earlier, Ref<Made> Value, Ref<Made> EarlierValue);

/// <summary>The first total of the group of a total that is the same one.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstTotal(Ref<Made> Total, Ref<Made> First);

[Stage(Reads = [typeof(Made), typeof(Holds)], Rules = [typeof(Comparing), typeof(Differing)])]
public static class Totalling
{
    // Where the totals of a group are, and what a total combines.
    const int TotalsOfGroup = 3, ValueOfTotal = 1;

    [Rule]
    static Facts<PartnerOf> Partners(Table<Compared> all, Table<Holds> ones, Table<Holds> others) =>
        from one in all
        join part in ones.Rows on one.One equals part.Of
        join other in others on new { Of = one.Other, part.Role, part.Place } equals new { other.Of, other.Role, other.Place }
        where part.As == other.As
        select new PartnerOf(part, one.Other);

    [Rule]
    static Facts<TotalPair> Pairs(Table<Holds> ones, Table<Holds> others, Table<Holds> values, Table<Holds> earlierValues) =>
        from one in ones
        where one.Of.Kind == NodeKind.Group && one.Role == TotalsOfGroup && one.Part.Kind == NodeKind.Total
        join other in others on one.Of equals other.Of
        where other.Role == TotalsOfGroup && other.Part.Kind == NodeKind.Total && other.Part.Number == one.Part.Number
        join value in values on new { Of = one.Part, Role = ValueOfTotal } equals new { value.Of, value.Role }
        join earlier in earlierValues on new { Of = other.Part, Role = ValueOfTotal } equals new { earlier.Of, earlier.Role }
        select new TotalPair(one.Part, other.Part, value.Part, earlier.Part);

    [Rule] static Facts<FirstTotal> Same(Table<TotalPair> all) => from one in all where one.Value == one.EarlierValue select new FirstTotal(one.Total, one.Earlier);

    [Rule]
    static Facts<FirstTotal> Alike(Table<TotalPair> all, Table<Compared> compared) =>
        from one in all
        where one.Value != one.EarlierValue
        join two in compared on new { One = one.Value, Other = one.EarlierValue } equals new { two.One, two.Other }
        where !two.One.Differs.Contains(two.Other)
        select new FirstTotal(one.Total, one.Earlier);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Comparing
{
    [Rule]
    static Facts<Compared> Arms(Table<Holds> ones, Table<Holds> others) =>
        from one in ones.Rows
        where one.Of.Kind == NodeKind.ChoosePiece && one.Role == 1
        join other in others.Rows on one.Of equals other.Of
        where other.Role == 2 && other.Part != one.Part
        select new Compared(one.Part, other.Part);

    [Rule] static Facts<Compared> Values(Table<TotalPair> all) => from one in all where one.Value != one.EarlierValue select new Compared(one.Value, one.EarlierValue);

    [Rule]
    static Facts<Compared> Parts(Table<Compared> all, Table<Holds> ones, Table<Holds> others) =>
        from one in all
        join part in ones on one.One equals part.Of
        join other in others on new { Of = one.Other, part.Role, part.Place } equals new { other.Of, other.Role, other.Place }
        where part.Part != other.Part
        select new Compared(part.Part, other.Part);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Differing
{
    // Two variables that are not one are different.
    [Rule]
    static Facts<Differs> Themselves(Table<Compared> all) =>
        from one in all
        where one.One.Kind != one.Other.Kind || one.One.Type != one.Other.Type || one.One.Table != one.Other.Table || one.One.Name != one.Other.Name || one.One.Number != one.Other.Number
            || one.One.Kind == NodeKind.Local
        select new Differs(one.One, one.Other);

    [Rule]
    static Facts<Differs> Lacking(Table<Compared> all, Table<Holds> ones) =>
        from one in all
        join part in ones.Rows on one.One equals part.Of
        where !part.PartnerOf.Contains(one.Other)
        select new Differs(one.One, one.Other);

    [Rule]
    static Facts<Differs> Inside(Table<Compared> all, Table<Holds> ones, Table<Holds> others) =>
        from one in all
        join part in ones on one.One equals part.Of
        join other in others on new { Of = one.Other, part.Role, part.Place } equals new { other.Of, other.Role, other.Place }
        where part.Part != other.Part && part.Part.Differs.Contains(other.Part)
        select new Differs(one.One, one.Other);
}
