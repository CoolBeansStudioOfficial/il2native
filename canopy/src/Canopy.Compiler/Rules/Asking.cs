using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What a rule that one clause says asks of rows, as rows and tests: what its joins, exists, expand and scans of flags mean. A test that is a
// conjunction is as many tests as it has parts, and one that only says a name is what the name stands for.

/// <summary>What a line of a rule's rows and tests is.</summary>
public enum Lay
{
    /// <summary>A scan: its row goes over its table.</summary>
    Row,

    /// <summary>A scan of a fact that only says something is so of rows: a row of those, of which the fact is so.</summary>
    FlagRow,

    /// <summary>A test.</summary>
    Test,

    /// <summary>A let, or the value of a present: the name stands for it.</summary>
    Name, Inside,

    /// <summary>That a key is what another one is.</summary>
    Equal,

    /// <summary>A row goes over the rows of a range.</summary>
    Expand,
}

/// <summary>What is made of a node where it is written: itself, what is in it, whether there is something in it, or in what is in it.</summary>
public enum Wrapping { Itself, Inside, Has, HasInside }

/// <summary>That a variable stands for a value, or for what is in an optional.</summary>
[Fact(Combine.Only)] public readonly partial record struct LetName(Ref<Node> Variable, Ref<Node> Value);

[Fact(Combine.Only)] public readonly partial record struct PresentName(Ref<Node> Variable, Ref<Node> Optional);

[Fact(Combine.Any)] public readonly partial record struct IsName(Ref<Node> Variable);

/// <summary>What a name stands for at the end: a value that is no name, or what is in an optional.</summary>
[Fact(Combine.Any)] public readonly partial record struct NameEnd(Ref<Node> Variable, Ref<Node> Is, Wrapping Wrap);

/// <summary>What something is that may only be a name, or asks whether there is something in one.</summary>
[Fact(Combine.Any)] public readonly partial record struct SaysInTheEnd(Ref<Node> Node, Ref<Node> Is, Wrapping Wrap);

/// <summary>How many tests a condition is: one, or as many as the two that it joins together.</summary>
[Fact(Combine.Only)] public readonly partial record struct Tested(Ref<Node> Node, long Count);

/// <summary>A part of a condition that is still to be looked at, and how many tests come before it.</summary>
[Fact(Combine.Any)] public readonly partial record struct OpenTest(Ref<Node> At, long Place, Ref<Node> Node);

[Fact(Combine.Any)] public readonly partial record struct Laid(Ref<Owner> Rule, Ref<Node> At, long Place, Lay What, Ref<Node> Node, Wrapping Wrap, Ref<Node>? Other);

/// <summary>A column of a row of flags, which is the row that the fact is about.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsKnownRow(Ref<Owner> Rule, Ref<Node> Column, Ref<Node> Scan);

[Stage(Reads = [typeof(Node), typeof(Inside), typeof(Typed), typeof(SaidAs), typeof(IsOverRows)], Rules = [typeof(Naming1), typeof(Standing), typeof(Numbering1), typeof(Conjoining)])]
public static class RowsAndTests
{
    // Where the parts of relations are.
    const int Keys = 2, OtherKeys = 3;
    /// <summary>More tests than any condition has.</summary>
    internal const long Endless = 4611686018427387904L;

    internal static bool IsConjunction(Ref<Node> node, Wrapping wrap) =>
        wrap == Wrapping.Itself && node.Kind == NodeKind.Binary && node.Operator == (int)BinaryKind.And && node.Type is { } type && type.Form == TypeForm.Primitive && type.Primitive == Primitive.Bool;

    [Rule]
    static Facts<OpenTest> Conditions(Table<SaidAs> all, Table<Node> nodes) =>
        from one in all
        where one.Kind == SayingKind.Whole
        join node in nodes.Rows on one.Rule equals node.Owner
        where node.Kind == NodeKind.Filter
        from condition in node.Second
        select new OpenTest(node, 0L, condition);

    [Rule]
    static Facts<Laid> Tests(Table<OpenTest> all, Table<SaysInTheEnd> said) =>
        from one in all
        join what in said on one.Node equals what.Node
        where !IsConjunction(what.Is, what.Wrap)
        select new Laid(one.At.Owner, one.At, one.Place, Lay.Test, what.Is, what.Wrap, null);

    [Rule]
    static Facts<Laid> Scans(Table<SaidAs> all, Table<Node> nodes) =>
        from one in all
        where one.Kind == SayingKind.Whole
        join node in nodes.Rows on one.Rule equals node.Owner
        where node.Kind == NodeKind.Scan
        select new Laid(one.Rule, node, 0L, node.IsOverRows ? Lay.FlagRow : Lay.Row, node, Wrapping.Itself, null);

    [Rule]
    static Facts<IsKnownRow> Known(Table<SaidAs> all, Table<Node> nodes, Table<Node> scans) =>
        from one in all
        where one.Kind == SayingKind.Whole
        join column in nodes.Rows on one.Rule equals column.Owner
        where column.Kind == NodeKind.ColumnOf
        join scan in scans.Rows on column.First equals scan.First
        where scan.Kind == NodeKind.Scan && scan.IsOverRows && scan.Owner == column.Owner
        select new IsKnownRow(one.Rule, column, scan);

    [Rule]
    static Facts<Laid> Lets(Table<SaidAs> all, Table<Node> nodes) =>
        from one in all
        where one.Kind == SayingKind.Whole
        join node in nodes.Rows on one.Rule equals node.Owner
        where node.Kind == NodeKind.Let
        select new Laid(one.Rule, node, 0L, Lay.Name, node, Wrapping.Itself, null);

    // There is something in the optional, and the variable stands for it.
    [Rule]
    static Facts<Laid> Presents(Table<SaidAs> all, Table<Node> nodes) =>
        from one in all
        where one.Kind == SayingKind.Whole
        join node in nodes.Rows on one.Rule equals node.Owner
        where node.Kind == NodeKind.Present
        select new Laid(one.Rule, node, 1L, Lay.Inside, node, Wrapping.Itself, null);

    [Rule]
    static Facts<Laid> Asked(Table<SaidAs> all, Table<Node> nodes) =>
        from one in all
        where one.Kind == SayingKind.Whole
        join node in nodes.Rows on one.Rule equals node.Owner
        where node.Kind == NodeKind.Present
        from optional in node.Second
        where !optional.IsName
        select new Laid(one.Rule, node, 0L, Lay.Test, optional, Wrapping.Has, null);

    [Rule]
    static Facts<Laid> AskedByName(Table<SaidAs> all, Table<Node> nodes, Table<NameEnd> ends) =>
        from one in all
        where one.Kind == SayingKind.Whole
        join node in nodes.Rows on one.Rule equals node.Owner
        where node.Kind == NodeKind.Present
        from optional in node.Second
        join end in ends on optional equals end.Variable
        select new Laid(one.Rule, node, 0L, Lay.Test, end.Is, end.Wrap == Wrapping.Inside ? Wrapping.HasInside : Wrapping.Has, null);

    [Rule]
    static Facts<Laid> Equals(Table<SaidAs> all, Table<Node> nodes, Table<Inside> keys, Table<Inside> others) =>
        from one in all
        where one.Kind == SayingKind.Whole
        join node in nodes.Rows on one.Rule equals node.Owner
        where node.Kind is NodeKind.Join or NodeKind.Exists
        join key in keys.Rows on new { Of = node, Role = Keys } equals new { key.Of, key.Role }
        join other in others.Rows on new { Of = node, Role = OtherKeys, key.Place } equals new { other.Of, other.Role, other.Place }
        select new Laid(one.Rule, node, (long)key.Place, Lay.Equal, key.Part, Wrapping.Itself, other.Part);

    [Rule]
    static Facts<Laid> Expands(Table<SaidAs> all, Table<Node> nodes) =>
        from one in all
        where one.Kind == SayingKind.Whole
        join node in nodes.Rows on one.Rule equals node.Owner
        where node.Kind == NodeKind.Expand
        select new Laid(one.Rule, node, 0L, Lay.Expand, node, Wrapping.Itself, null);
}

/// <summary>Which variables are names, and what they stand for.</summary>
static class Naming1
{
    [Rule] static Facts<LetName> Lets(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let from variable in node.Second from value in node.Third select new LetName(variable, value);

    [Rule] static Facts<PresentName> Presents(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Present from optional in node.Second from variable in node.Third select new PresentName(variable, optional);

    [Rule] static Facts<IsName> ByLet(Table<LetName> all) => from one in all select new IsName(one.Variable);

    [Rule] static Facts<IsName> ByPresent(Table<PresentName> all) => from one in all select new IsName(one.Variable);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Standing
{
    [Rule] static Facts<NameEnd> Inside(Table<PresentName> all) => from one in all select new NameEnd(one.Variable, one.Optional, Wrapping.Inside);

    [Rule] static Facts<NameEnd> Value(Table<LetName> all) => from one in all where !one.Value.IsName select new NameEnd(one.Variable, one.Value, Wrapping.Itself);

    [Rule] static Facts<NameEnd> Further(Table<LetName> all, Table<NameEnd> ends) => from one in all join end in ends on one.Value equals end.Variable select new NameEnd(one.Variable, end.Is, end.Wrap);

    [Rule]
    static Facts<SaysInTheEnd> Plain(Table<Node> nodes) =>
        from node in nodes.Rows
        where Ordering.IsExpression(node.Kind) && !node.IsName && node.Kind != NodeKind.HasValue
        select new SaysInTheEnd(node, node, Wrapping.Itself);

    [Rule]
    static Facts<SaysInTheEnd> Asks(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.HasValue from optional in node.First where !optional.IsName select new SaysInTheEnd(node, node, Wrapping.Itself);

    [Rule]
    static Facts<SaysInTheEnd> AsksByName(Table<Node> nodes, Table<NameEnd> ends) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.HasValue
        from optional in node.First
        join end in ends on optional equals end.Variable
        select new SaysInTheEnd(node, end.Is, end.Wrap == Wrapping.Inside ? Wrapping.HasInside : Wrapping.Has);

    [Rule] static Facts<SaysInTheEnd> Named(Table<NameEnd> all) => from one in all where one.Wrap == Wrapping.Inside select new SaysInTheEnd(one.Variable, one.Is, one.Wrap);

    [Rule]
    static Facts<SaysInTheEnd> NamedValue(Table<NameEnd> all, Table<SaysInTheEnd> said) =>
        from one in all where one.Wrap == Wrapping.Itself join what in said on one.Is equals what.Node select new SaysInTheEnd(one.Variable, what.Is, what.Wrap);
}

[Repeat(BoundedBy = "how deep conditions are")]
static class Numbering1
{
    [Rule]
    static Facts<Tested> One(Table<SaysInTheEnd> said) => from what in said where !RowsAndTests.IsConjunction(what.Is, what.Wrap) select new Tested(what.Node, 1L);

    [Rule]
    static Facts<Tested> Both(Table<SaysInTheEnd> said, Table<Tested> ones, Table<Tested> others) =>
        from what in said
        where RowsAndTests.IsConjunction(what.Is, what.Wrap)
        from left in what.Is.First
        from right in what.Is.Second
        join one in ones on left equals one.Node
        join other in others on right equals other.Node
        where one.Count < RowsAndTests.Endless && other.Count < RowsAndTests.Endless
        select new Tested(what.Node, one.Count + other.Count);
}

[Repeat(BoundedBy = "how deep conditions are")]
static class Conjoining
{
    [Rule]
    static Facts<OpenTest> Left(Table<OpenTest> all, Table<SaysInTheEnd> said) =>
        from one in all
        join what in said on one.Node equals what.Node
        where RowsAndTests.IsConjunction(what.Is, what.Wrap)
        from part in what.Is.First
        select new OpenTest(one.At, one.Place, part);

    [Rule]
    static Facts<OpenTest> Right(Table<OpenTest> all, Table<SaysInTheEnd> said, Table<Tested> counts) =>
        from one in all
        join what in said on one.Node equals what.Node
        where RowsAndTests.IsConjunction(what.Is, what.Wrap)
        from before in what.Is.First
        from part in what.Is.Second
        join count in counts on before equals count.Node
        where one.Place >= 0L && one.Place < 1000000000L
        select new OpenTest(one.At, one.Place + count.Count, part);
}
