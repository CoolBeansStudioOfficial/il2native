using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>What something that was recorded is made of.</summary>
[Fact(Combine.Any)] public readonly partial record struct MadeOf(Ref<Recorded> Of, Ref<Quantity>? A, Ref<Quantity>? B, Ref<Quantity>? C);

/// <summary>The quantity that something recorded is.</summary>
[Fact(Combine.Only)] public readonly partial record struct Stands(Ref<Recorded> Of, Ref<Quantity> Is);

/// <summary>When a quantity was first said. What it is made of was said before. Lines that nothing else puts in an order have this one.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstSaid(Ref<Quantity> Of, int Number);

/// <summary>Finds which quantities there are.</summary>
[Stage(
    Reads = [
        typeof(Slot), typeof(Body), typeof(Block), typeof(Effect), typeof(LeafKind), typeof(Shape), typeof(KeptColumn), typeof(Kept), typeof(FactPlace), typeof(Said), typeof(Recorded)],
    Rules = [typeof(Becoming)])]
public static class Quantities
{
    [Rule] static Facts<FirstSaid> Firsts(Table<Recorded> all) => from one in all.Rows from q in one.Stands select new FirstSaid(q, one.Order);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Becoming
{
    [Rule] static Facts<MadeOf> OfNothing(Table<Recorded> all) => from one in all.Rows where one.A is null && one.B is null && one.C is null select new MadeOf(one, null, null, null);

    [Rule]
    static Facts<MadeOf> OfOne(Table<Recorded> all) =>
        from one in all.Rows where one.B is null && one.C is null from part in one.A from a in part.Stands select new MadeOf(one, a, null, null);

    [Rule]
    static Facts<MadeOf> OfTwo(Table<Recorded> all) =>
        from one in all.Rows where one.C is null from first in one.A from second in one.B from a in first.Stands from b in second.Stands select new MadeOf(one, a, b, null);

    [Rule]
    static Facts<MadeOf> OfThree(Table<Recorded> all) =>
        from one in all.Rows
        from first in one.A from second in one.B from third in one.C
        from a in first.Stands from b in second.Stands from c in third.Stands
        select new MadeOf(one, a, b, c);

    [Rule]
    static Facts<Quantity> Made(Table<MadeOf> all) =>
        from made in all let one = made.Of select new Quantity(one.Body, one.Form, one.Shape, one.Size, one.Kind, one.Number, one.Kept, one.Place, one.Said, one.Pin, made.A, made.B, made.C);

    [Rule]
    static Facts<Stands> Found(Table<MadeOf> all, Table<Quantity> quantities) =>
        from made in all
        let one = made.Of
        join q in quantities.Rows
            on new { one.Body, one.Form, one.Shape, one.Size, one.Kind, one.Number, one.Kept, one.Place, one.Said, one.Pin, made.A, made.B, made.C }
            equals new { q.Body, q.Form, q.Shape, q.Size, q.Kind, q.Number, q.Kept, q.Place, q.Said, q.Pin, q.A, q.B, q.C }
        select new Stands(one, q);
}
