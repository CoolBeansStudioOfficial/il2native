using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>That something outside of repeats makes a fact.</summary>
/// <param name="IsPlain">Whether everything that does looks at one row alone.</param>
[Fact(Combine.All)] public readonly partial record struct MadeOutside(Ref<Declared> Fact, bool IsPlain);

/// <summary>That a solution carries something from row to row.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsCarrying(Ref<Owner> Solution);

/// <summary>That a repeat finds something else than that something is so of rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct FindsMore(Ref<Together> Repeat);

/// <summary>The variable of the rows of a table that is gone over.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsScanned(Ref<Node> Variable);

/// <summary>That a fact must be there.</summary>
[Fact(Combine.Any)] public readonly partial record struct MustStay(Ref<Declared> Fact);

/// <summary>That repeats are to go over what a fact is made from.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsBypassed(Ref<Declared> Fact);

/// <summary>
/// Finds the facts that repeats need not go over, because they can go over the rows that these are made from. That leaves the facts without
/// a use. A repeat whose facts only say that something is so looks at each row once, so rows that say the same twice cost less than finding
/// them.
/// </summary>
[Stage(
    Reads = [typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(GivenOut), typeof(Reading), typeof(NamedIn)])]
public static class Bypassing
{
    internal static bool HasValue(Ref<Declared> fact) => fact.Combine != Combining.Union && fact.Keys < fact.Columns.Count;

    /// <summary>Whether a fact only says that something is so of a row.</summary>
    internal static bool IsFlag(Ref<Declared> fact) =>
        fact.Combine != Combining.Union && fact.Keys == 1 && fact.Columns.Count == 1 && fact.Nesting == 0 && fact.Columns.At(0) is { } about && about.Type.Form == TypeForm.Ref;

    /// <summary>The table that a type refers to a row of.</summary>
    internal static Ref<Declared>? RowOf(Ref<Typed> type) =>
        type.Form == TypeForm.Ref ? type.Declared : type.Form == TypeForm.Optional && type.Of is { } inside && inside.Form == TypeForm.Ref ? inside.Declared : null;

    [Rule]
    static Facts<FindsMore> More(Table<Owner> owners) =>
        from rule in owners.Rows where rule.Kind == OwnerKind.Rule from output in rule.Root.Second from fact in output.Declared where !IsFlag(fact) select new FindsMore(rule.In);

    [Rule] static Facts<IsScanned> Scanned(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Scan from variable in node.First select new IsScanned(variable);

    [Rule]
    static Facts<IsCarrying> Carrying(Table<Node> nodes) =>
        from node in nodes.Rows where node.Owner.Kind == OwnerKind.Solution && node.Kind is NodeKind.CarriedState or NodeKind.CarriedTotal or NodeKind.Climbed select new IsCarrying(node.Owner);

    [Rule]
    static Facts<MadeOutside> Outside(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Emit && !node.Owner.In.IsRepeat from fact in node.Declared select new MadeOutside(fact, node.Owner.Kind == OwnerKind.Solution && !node.Owner.IsCarrying);

    [Rule] static Facts<MustStay> Needed(Table<GivenOut> all) => from one in all select new MustStay(one.Fact);

    [Rule] static Facts<MustStay> NamedOutside(Table<NamedIn> all) => from one in all where !one.Owner.In.IsRepeat select new MustStay(one.Table);

    [Rule] static Facts<MustStay> ByKind(Table<MadeOutside> all) => from one in all where !one.IsPlain || one.Fact.Limit > 0 || one.Fact.Nesting > 0 || HasValue(one.Fact) select new MustStay(one.Fact);

    [Rule] static Facts<MustStay> Grown(Table<Owner> owners) => from rule in owners.Rows where rule.Kind == OwnerKind.Rule && rule.In.IsRepeat from output in rule.Root.Second from fact in output.Declared select new MustStay(fact);

    [Rule] static Facts<MustStay> ByReader(Table<Reading> readings) => from one in readings where one.Owner.Kind == OwnerKind.Function || !one.Owner.In.IsRepeat || one.Owner.In.FindsMore select new MustStay(one.Declared);

    // A rule may only go over it once, and use nothing but its columns.
    [Rule] static Facts<MustStay> Asked(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.FactOf from fact in node.Declared select new MustStay(fact);

    [Rule]
    static Facts<MustStay> Twice(Table<Node> nodes) =>
        from one in nodes.Rows
        where one.Kind == NodeKind.Scan
        join other in nodes.Rows on new { one.Owner, one.Kind, one.Declared } equals new { other.Owner, other.Kind, other.Declared }
        where one != other
        from fact in one.Declared
        select new MustStay(fact);

    [Rule]
    static Facts<MustStay> RowItself(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Of.Kind is not (NodeKind.ColumnOf or NodeKind.Scan) && Ordering.IsExpression(part.Part.Kind)
        from type in part.Part.Type
        from fact in RowOf(type)
        select new MustStay(fact);

    [Rule]
    static Facts<MustStay> OtherRow(Table<Node> nodes) =>
        from node in nodes.Rows where Ordering.IsExpression(node.Kind) && !node.IsScanned from type in node.Type from fact in RowOf(type) select new MustStay(fact);

    [Rule] static Facts<IsBypassed> Bypassed(Table<MadeOutside> all) => from one in all where !one.Fact.MustStay select new IsBypassed(one.Fact);
}

/// <summary>Finds the facts that repeats go around.</summary>
[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(Equation), typeof(HeldByStep), typeof(GivenOut), typeof(byte)],
    Stages = [typeof(StepUsing), typeof(Bypassing)],
    Outputs = [typeof(IsBypassed), typeof(StepNeeds)])]
public static partial class FactBypassing;
