using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>What a variable of a rule is a name for.</summary>
[Fact(Combine.Only)] public readonly partial record struct NameOf(Ref<Node> Variable, Ref<Node> Value);

/// <summary>The optional that a variable is what is inside of.</summary>
[Fact(Combine.Only)] public readonly partial record struct InsideOf(Ref<Node> Variable, Ref<Node> Optional);

/// <summary>What something is that may only be a name for it.</summary>
[Fact(Combine.Only)] public readonly partial record struct Plain(Ref<Node> Node, Ref<Node> Is);

/// <summary>That something depends on a total of the rows before a row.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsTotal(Ref<Node> Node);

/// <summary>That something uses what is in an optional, which means nothing where there is none.</summary>
[Fact(Combine.Any)] public readonly partial record struct UsesInside(Ref<Node> Node);

/// <summary>How much something is, written out.</summary>
/// <param name="HasNames">Whether names were replaced in it.</param>
public readonly record struct Length(int Parts, bool HasNames);

[Fact(Combine.Only)] public readonly partial record struct LengthOf(Ref<Node> Node, Length Length);

/// <summary>How much the parts up to one are.</summary>
[Fact(Combine.Only)] public readonly partial record struct LengthUpTo(Ref<Node> Node, int Number, Length Length);

/// <summary>A relation that the rows of a rule go through.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsStep(Ref<Node> Step);

/// <summary>What the rows of a step begin with.</summary>
[Fact(Combine.Only)] public readonly partial record struct BeginsWith(Ref<Node> Step, Ref<Node> First);

/// <summary>A step up to this one in which each row goes over the rows of a range.</summary>
[Fact(Combine.Any)] public readonly partial record struct GoesOver(Ref<Node> Step, Ref<Node> Over);

[Fact(Combine.Any)] public readonly partial record struct HasRange(Ref<Node> Step);

/// <summary>That rows are left out up to a step.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasTest(Ref<Node> Step);

/// <summary>That this depends on a total.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasTestOfTotal(Ref<Node> Step);

/// <summary>That something is carried along the rows up to a step.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasCarried(Ref<Node> Step);

/// <summary>A step of a rule that is in the general form, and how many steps are before it.</summary>
[Fact(Combine.Any)] public readonly partial record struct Formed(Ref<Owner> Rule, Ref<Node> Step, int Before);

/// <summary>That rows are left out up to a step, by a test that says more than that something is so.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSifted(Ref<Node> Step);

/// <summary>How many steps are before one.</summary>
[Fact(Combine.Only)] public readonly partial record struct StepsBefore(Ref<Node> Step, int Number);

/// <summary>The variable that goes over the rows of a relation.</summary>
[Fact(Combine.Only)] public readonly partial record struct RowVariable(Ref<Node> Relation, Ref<Node> Variable);

/// <summary>Something that puts rows in an order: a step, or bytes that are written.</summary>
[Fact(Combine.Any)] public readonly partial record struct Ordered(Ref<Node> By, Ref<Node> Rows);

/// <summary>The variables of the rows that are put in an order, the outer one first.</summary>
[Fact(Combine.Only)] public readonly partial record struct OrderedRow(Ref<Node> By, int Number, Ref<Node> Variable);

/// <summary>What a key of an order is, if it goes up.</summary>
[Fact(Combine.Only)] public readonly partial record struct KeyIs(Ref<Node> By, int Number, Ref<Node> Plain);

/// <summary>That so many keys say no more than the order that so many of the variables have already.</summary>
[Fact(Combine.Any)] public readonly partial record struct OrderMatches(Ref<Node> By, int Variables, int Keys);

/// <summary>The same with some of the columns that tell the rows of the next variable apart.</summary>
[Fact(Combine.Any)] public readonly partial record struct ColumnsMatch(Ref<Node> By, int Variable, int First, int Columns);

/// <summary>That an order is the one that the rows have already.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsNaturalOrder(Ref<Node> By);

/// <summary>That a part of a rule is nothing that one pass over rows in their order can do.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsMisfit(Ref<Node> Node);

/// <summary>That a rule needs more than one pass over rows in their order.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsNotGeneral(Ref<Owner> Rule);

/// <summary>That some rule goes through a table, or reads a fact that is made for each row of it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsGoneThrough(Ref<Declared> Table);

/// <summary>The first column of ranges that rules go through a table along.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstAlong(Ref<Declared> Table, Ref<Node> Range);

/// <summary>That all rules are to go through a table along a column of ranges, which is taken to cover it exactly.</summary>
[Fact(Combine.Any)] public readonly partial record struct TiledBy(Ref<Declared> Table, Ref<Declared> Owner, Ref<Name> Column);

/// <summary>
/// Finds the rules that have the general form. Their rows are those of a table, or of a range of each row of a table, in their order. Each row
/// is tested and values are computed for it, and what is carried along the rows does not depend on totals.
/// Where rules go through each range of a column and others go through the whole table, all of them can do the first.
/// </summary>
/// <summary>A description of bytes that a rule writes, itself or through another one.</summary>
[Fact(Combine.Any)] public readonly partial record struct DescribedBy(Ref<Owner> Rule, Ref<Owner> Description);

/// <summary>How many parts all of those have.</summary>
[Fact(Combine.Sum)] public readonly partial record struct WrittenParts(Ref<Owner> Rule, long Count);

/// <summary>How many pieces of bytes the rule and those descriptions say, with the calls of others.</summary>
[Fact(Combine.Sum)] public readonly partial record struct WrittenPieces(Ref<Owner> Rule, long Count);

[Stage(
    Reads = [typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(PartNumber), typeof(FirstPart), typeof(LastPart)],
    Rules = [typeof(WritingOn), typeof(ReadingOn), typeof(Understanding), typeof(Measuring), typeof(Stepping), typeof(Matching)])]
public static class Generalizing
{
    /// <summary>The most that an expression may become when names are replaced in it.</summary>
    /// <remarks>
    /// Measured at 7e72006d5: up to 101 parts are seen, but 4 times the number changes no file of the examples, the front end or the own rules
    /// except for the number itself.
    /// </remarks>
    const int Most = 64;

    /// <summary>The step of a rule that it is made with, if it goes over the rows of a range.</summary>
    internal static bool IsOver(Ref<Node> step) => step.Kind == NodeKind.Expand || (step.Kind == NodeKind.SolveSequence && step.Second is not null);

    /// <summary>Whether a relation takes the rows of another one by one.</summary>
    internal static bool HasInput(Ref<Node> step) => step.Kind is NodeKind.Filter or NodeKind.Let or NodeKind.Present or NodeKind.Number or NodeKind.RunningTotal || IsOver(step);

    internal static bool IsTree(NodeKind kind) => kind is NodeKind.SolveDown or NodeKind.SolveUp or NodeKind.Follow or NodeKind.Collapse or NodeKind.Visit;

    static bool IsBeginning(Ref<Node> step) => step.Kind == NodeKind.Scan || IsTree(step.Kind) || (step.Kind == NodeKind.SolveSequence && step.First is { } input && input.Kind == NodeKind.Unit);

    static bool IsTooLong(Ref<Node>? node) => node is { } known && known.LengthOf is { } length && length.HasNames && length.Parts > Most;

    [Rule]
    static Facts<NameOf> Names(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let from variable in node.Second from value in node.Third select new NameOf(variable, value);

    [Rule]
    static Facts<InsideOf> Insides(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Present from optional in node.Second from variable in node.Third select new InsideOf(variable, optional);

    [Rule] static Facts<RowVariable> Variables(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind != NodeKind.Group && part.Role == Ordering.RoleOfRow(part.Of.Kind) select new RowVariable(part.Of, part.Part);

    // What does not fit.

    [Rule] static Facts<IsMisfit> Beginnings(Table<IsStep> steps) => from one in steps where !HasInput(one.Step) && !IsBeginning(one.Step) select new IsMisfit(one.Step);

    // Only the rows of a table itself can be gone over in ranges, and nothing may be carried along them. Where a test fails a range may be
    // anything, so then only one that always means something can be gone over.
    [Rule]
    static Facts<IsMisfit> Ranges(Table<IsStep> steps) =>
        from one in steps
        where IsOver(one.Step)
        from input in one.Step.First
        from range in one.Step.Second
        from first in input.BeginsWith
        where first.Kind != NodeKind.Scan || input.HasCarried || input.HasRange || IsTooLong(range)
            || (input.HasTest && (one.Step.Kind == NodeKind.SolveSequence || range.UsesInside))
            || (one.Step.Kind == NodeKind.SolveSequence && IsTooLong(one.Step.Third))
        select new IsMisfit(one.Step);

    // Two rows together must do the same kind of thing as one, whatever the totals before them are.
    [Rule]
    static Facts<IsMisfit> Totals(Table<IsStep> steps) =>
        from one in steps
        where one.Step.Kind is NodeKind.Number or NodeKind.RunningTotal
        from input in one.Step.First
        from second in one.Step.Second
        where input.HasTestOfTotal || (second.NeedsTotal && one.Step.Kind == NodeKind.RunningTotal)
        select new IsMisfit(one.Step);

    [Rule] static Facts<IsMisfit> Orders(Table<Ordered> all) => from one in all where !one.By.IsNaturalOrder select new IsMisfit(one.By);

    /// <summary>
    /// The most parts that the descriptions of a rule may have that becomes part of a solution. How long every one is is said in one expression there, for each row. A kernel with that takes a card's
    /// driver longer than in proportion to translate, and that of three outputs with the text of all kernels of a program made NVIDIA's end the process: 90 MB (2026-12-29).
    /// </summary>
    const int MostWritten = 1500;

    [Rule] static Facts<WrittenParts> Parts(Table<DescribedBy> all) => from one in all select new WrittenParts(one.Rule, one.Description.Nodes.Count);

    static bool IsPiece(Ref<Node> node) => node.Kind is NodeKind.FixedPiece or NodeKind.LebPiece or NodeKind.RangePiece or NodeKind.TextPiece or NodeKind.CallPiece;

    [Rule] static Facts<WrittenPieces> OwnPieces(Table<Node> nodes) => from node in nodes.Rows where IsPiece(node) && IsOwn(node.Owner) select new WrittenPieces(node.Owner, 1);

    [Rule] static Facts<WrittenPieces> Pieces(Table<DescribedBy> all) => from one in all from node in one.Description.Nodes.Rows where IsPiece(node) select new WrittenPieces(one.Rule, 1);

    // One kernel of a solution makes all pieces of a row, and through WebGPU none may make more than so many.
    [Rule]
    static Facts<IsNotGeneral> WritesTooMuch(Table<Owner> owners) =>
        from rule in owners.Rows where IsOwn(rule) && (rule.WrittenParts > MostWritten || rule.WrittenPieces > ByteWriting.MostInWebGpu) select new IsNotGeneral(rule);

    [Rule] static Facts<IsNotGeneral> NotGeneral(Table<IsMisfit> all) => from one in all select new IsNotGeneral(one.Node.Owner);

    [Rule]
    static Facts<FindsValues> WithValues(Table<Owner> owners) =>
        from rule in owners.Rows where rule.Kind == OwnerKind.Rule && rule.In.IsRepeat from output in rule.Root.Second from fact in output.Declared where Bypassing.HasValue(fact) || fact.Nesting > 0 select new FindsValues(rule.In);

    // Tilings.

    static bool IsGeneral(Ref<Owner> owner) => IsOwn(owner) && !owner.IsNotGeneral;

    /// <summary>Whether something is a rule of its own, and not one of a repeat.</summary>
    internal static bool IsOwn(Ref<Owner> owner) => owner.Kind == OwnerKind.Rule && !owner.In.IsRepeat;

    [Rule]
    static Facts<FirstAlong> Along(Table<IsStep> steps) =>
        from one in steps
        where IsOver(one.Step) && IsGeneral(one.Step.Owner)
        from range in one.Step.Second
        from column in range.Plain
        where column.Kind == NodeKind.ColumnOf && column.Declared is { } owner && !owner.IsFact
        from input in one.Step.First
        from first in input.BeginsWith
        from row in column.First
        where row.Plain == first.RowVariable
        from type in column.Type
        from table in type.Declared
        where !table.IsFact
        select new FirstAlong(table, column);

    [Rule]
    static Facts<IsGoneThrough> Through(Table<Owner> owners) =>
        from owner in owners.Rows
        where IsGeneral(owner)
        from rows in owner.Root.First
        where !rows.HasRange
        from first in rows.BeginsWith from row in first.RowVariable from type in row.Type from table in type.Declared
        select new IsGoneThrough(table);

    // One value of a row, or one for it.
    [Rule]
    static Facts<IsGoneThrough> ByFacts(Table<Reading> readings) =>
        from one in readings
        where one.Declared.IsFact && one.Declared.Combine != Combining.Union && one.Declared.Keys == 1
        from about in one.Declared.Columns.At(0)
        where about.Type.Form == TypeForm.Ref
        from table in about.Type.Declared
        select new IsGoneThrough(table);

    [Rule]
    static Facts<TiledBy> Tiled(Table<FirstAlong> all) =>
        from one in all where one.Table.IsGoneThrough from owner in one.Range.Declared from column in one.Range.Name select new TiledBy(one.Table, owner, column);

    // The general form.

    /// <summary>Whether a step is a test that leaves nothing out.</summary>
    internal static bool IsTrivial(Ref<Node> step) => step.Kind == NodeKind.Filter && step.Second is { } test && test.Kind == NodeKind.Const && test.Number == 1;

    static bool IsAfterTests(Ref<Node> step) => HasInput(step) && step.First is { } input && input.IsSifted;

    /// <summary>The lines that are written for a step. Where tests come before it, its own joins theirs.</summary>
    static Passage PassageOf(Ref<Node> step) => step.Kind switch
    {
        NodeKind.Scan => Passage.Rows,
        NodeKind.Filter => IsTrivial(step) ? Passage.TestTrivial : IsAfterTests(step) ? Passage.TestMore : Passage.Test,
        NodeKind.Let => Passage.Name,
        NodeKind.Present => IsAfterTests(step) ? Passage.PresentMore : Passage.Present,
        NodeKind.Expand => Passage.Over,
        NodeKind.SolveSequence => IsOver(step) ? Passage.SequenceOver : Passage.Sequence,
        NodeKind.Number => Passage.Numbered,
        NodeKind.RunningTotal => IsAfterTests(step) ? Passage.TotaledMore : Passage.Totaled,
        NodeKind.Visit => Passage.Visited,
        _ => Passage.Climbed,
    };

    [Rule]
    static Facts<Formed> Forms(Table<IsStep> steps) =>
        from one in steps where IsGeneral(one.Step.Owner) from before in one.Step.StepsBefore select new Formed(one.Step.Owner, one.Step, before);

    [Rule] static Facts<Begun> Equations(Table<IsStep> steps) => from one in steps where IsGeneral(one.Step.Owner) select new Begun(one.Step, one.Step.Owner, PassageOf(one.Step));

    // Orders.

    [Rule]
    static Facts<Ordered> InSteps(Table<IsStep> steps) => from one in steps where one.Step.Kind is NodeKind.Number or NodeKind.RunningTotal from rows in one.Step.First select new Ordered(one.Step, rows);

    [Rule]
    static Facts<Ordered> Written(Table<Owner> owners) =>
        from rule in owners.Rows where IsOwn(rule) from rows in rule.Root.First from output in rule.Root.Second where output.Kind == NodeKind.WriteBytes select new Ordered(output, rows);

    [Rule] static Facts<OrderedRow> Outer(Table<Ordered> all) => from one in all from first in one.Rows.BeginsWith from variable in first.RowVariable select new OrderedRow(one.By, 0, variable);

    [Rule]
    static Facts<OrderedRow> Inner(Table<Ordered> all, Table<GoesOver> overs) =>
        from one in all join over in overs on one.Rows equals over.Step where !IsSecond(over.Over) from variable in over.Over.RowVariable select new OrderedRow(one.By, 1, variable);

    /// <summary>Whether a step before one that goes over ranges does that too. Such a rule does not fit anyway.</summary>
    static bool IsSecond(Ref<Node> over) => over.First is { } input && input.HasRange;

    [Rule]
    static Facts<KeyIs> Keys(Table<Inside> parts) =>
        from part in parts.Rows where part.Part.Kind == NodeKind.SortKey && part.Part.Operator == 0 from value in part.Part.First from plain in value.Plain select new KeyIs(part.Of, part.Place, plain);

    [Rule]
    static Facts<IsNaturalOrder> Natural(Table<OrderMatches> all, Table<Ordered> orders) =>
        from one in all join order in orders on one.By equals order.By where one.Variables == (order.Rows.HasRange ? 2 : 1) select new IsNaturalOrder(one.By);
}

[Repeat(BoundedBy = "how deep descriptions call each other")]
static class WritingOn
{
    [Rule]
    static Facts<DescribedBy> Itself(Table<Node> nodes, Table<Owner> owners) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.CallPiece && Generalizing.IsOwn(node.Owner)
        join description in owners.Rows on new { node.Name, node.Owner.In, Kind = OwnerKind.Function } equals new { description.Name, description.In, description.Kind }
        select new DescribedBy(node.Owner, description);

    [Rule]
    static Facts<DescribedBy> Further(Table<DescribedBy> all, Table<Node> nodes, Table<Owner> owners) =>
        from one in all
        join node in nodes.Rows on one.Description equals node.Owner
        where node.Kind == NodeKind.CallPiece
        join description in owners.Rows on new { node.Name, node.Owner.In, Kind = OwnerKind.Function } equals new { description.Name, description.In, description.Kind }
        select new DescribedBy(one.Rule, description);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Understanding
{
    [Rule] static Facts<Plain> Itself(Table<Node> nodes) => from node in nodes.Rows where Ordering.IsExpression(node.Kind) && node.NameOf is null select new Plain(node, node);

    [Rule] static Facts<Plain> ByName(Table<NameOf> names) => from name in names from plain in name.Value.Plain select new Plain(name.Variable, plain);

    [Rule]
    static Facts<NeedsTotal> Totals(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind is NodeKind.Number or NodeKind.RunningTotal from variable in node.Kind == NodeKind.Number ? node.Second : node.Third select new NeedsTotal(variable);

    [Rule] static Facts<NeedsTotal> TotalInParts(Table<Inside> parts) => from part in parts.Rows where Ordering.IsExpression(part.Of.Kind) && part.Part.NeedsTotal select new NeedsTotal(part.Of);

    [Rule] static Facts<NeedsTotal> TotalByName(Table<NameOf> names) => from name in names where name.Value.NeedsTotal select new NeedsTotal(name.Variable);

    [Rule] static Facts<NeedsTotal> TotalInside(Table<InsideOf> insides) => from one in insides where one.Optional.NeedsTotal select new NeedsTotal(one.Variable);

    [Rule] static Facts<UsesInside> Inside(Table<InsideOf> insides) => from one in insides select new UsesInside(one.Variable);

    [Rule] static Facts<UsesInside> Insides(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.ValueOf select new UsesInside(node);

    [Rule] static Facts<UsesInside> InsideInParts(Table<Inside> parts) => from part in parts.Rows where Ordering.IsExpression(part.Of.Kind) && part.Part.UsesInside select new UsesInside(part.Of);

    [Rule] static Facts<UsesInside> InsideByName(Table<NameOf> names) => from name in names where name.Value.UsesInside select new UsesInside(name.Variable);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Measuring
{
    static Length With(Length one, Length other) => new(Math.Min(1 << 20, one.Parts + other.Parts), one.HasNames || other.HasNames);

    [Rule]
    static Facts<LengthOf> Single(Table<Node> nodes) =>
        from node in nodes.Rows where Ordering.IsExpression(node.Kind) && node.LastPart is null && node.NameOf is null && node.InsideOf is null select new LengthOf(node, new Length(1, false));

    [Rule] static Facts<LengthOf> ByName(Table<NameOf> names) => from name in names from length in name.Value.LengthOf select new LengthOf(name.Variable, With(length, new Length(0, true)));

    [Rule] static Facts<LengthOf> Inside(Table<InsideOf> insides) => from one in insides from length in one.Optional.LengthOf select new LengthOf(one.Variable, With(length, new Length(1, true)));

    [Rule]
    static Facts<LengthUpTo> First(Table<Inside> parts) =>
        from part in parts.Rows from number in part.PartNumber where number == part.Of.FirstPart from length in part.Part.LengthOf select new LengthUpTo(part.Of, number, With(length, new Length(1, false)));

    [Rule]
    static Facts<LengthUpTo> Next(Table<LengthUpTo> all, Table<Inside> parts) =>
        from part in parts.Rows
        from number in part.PartNumber
        join before in all on new { Node = part.Of, Number = number - 1 } equals new { before.Node, before.Number }
        from length in part.Part.LengthOf
        select new LengthUpTo(part.Of, number, With(before.Length, length));

    [Rule] static Facts<LengthOf> Last(Table<LengthUpTo> all) => from one in all where one.Number == one.Node.LastPart select new LengthOf(one.Node, one.Length);
}

[Repeat(BoundedBy = "how many steps a rule has")]
static class Stepping
{
    [Rule]
    static Facts<IsSifted> Tests(Table<IsStep> all) =>
        from one in all where one.Step.Kind is NodeKind.Present or NodeKind.Visit || (one.Step.Kind == NodeKind.Filter && !Generalizing.IsTrivial(one.Step)) select new IsSifted(one.Step);

    [Rule] static Facts<IsSifted> TestedBefore(Table<IsStep> all) => from one in all where Generalizing.HasInput(one.Step) from input in one.Step.First where input.IsSifted select new IsSifted(one.Step);

    [Rule] static Facts<StepsBefore> NoneBefore(Table<IsStep> all) => from one in all where !Generalizing.HasInput(one.Step) select new StepsBefore(one.Step, 0);

    [Rule] static Facts<StepsBefore> MoreBefore(Table<IsStep> all) => from one in all where Generalizing.HasInput(one.Step) from input in one.Step.First from before in input.StepsBefore select new StepsBefore(one.Step, before + 1);

    [Rule] static Facts<IsStep> All(Table<Owner> owners) => from rule in owners.Rows where Generalizing.IsOwn(rule) from rows in rule.Root.First select new IsStep(rows);

    [Rule] static Facts<IsStep> Inputs(Table<IsStep> all) => from one in all where Generalizing.HasInput(one.Step) from input in one.Step.First select new IsStep(input);

    [Rule] static Facts<BeginsWith> Itself(Table<IsStep> all) => from one in all where !Generalizing.HasInput(one.Step) select new BeginsWith(one.Step, one.Step);

    [Rule] static Facts<BeginsWith> LikeInput(Table<IsStep> all) => from one in all where Generalizing.HasInput(one.Step) from input in one.Step.First from first in input.BeginsWith select new BeginsWith(one.Step, first);

    [Rule] static Facts<GoesOver> Over(Table<IsStep> all) => from one in all where Generalizing.IsOver(one.Step) select new GoesOver(one.Step, one.Step);

    [Rule] static Facts<GoesOver> OverBefore(Table<IsStep> all, Table<GoesOver> overs) => from one in all where Generalizing.HasInput(one.Step) join over in overs on one.Step.First equals over.Step select new GoesOver(one.Step, over.Over);

    [Rule] static Facts<HasRange> Range(Table<GoesOver> overs) => from over in overs select new HasRange(over.Step);

    [Rule] static Facts<HasTest> Test(Table<IsStep> all) => from one in all where one.Step.Kind is NodeKind.Filter or NodeKind.Present or NodeKind.Visit select new HasTest(one.Step);

    [Rule] static Facts<HasTest> TestBefore(Table<IsStep> all) => from one in all where Generalizing.HasInput(one.Step) from input in one.Step.First where input.HasTest select new HasTest(one.Step);

    [Rule]
    static Facts<HasTestOfTotal> OfTotal(Table<IsStep> all) => from one in all where one.Step.Kind is NodeKind.Filter or NodeKind.Present from test in one.Step.Second where test.NeedsTotal select new HasTestOfTotal(one.Step);

    [Rule] static Facts<HasTestOfTotal> OfTotalBefore(Table<IsStep> all) => from one in all where Generalizing.HasInput(one.Step) from input in one.Step.First where input.HasTestOfTotal select new HasTestOfTotal(one.Step);

    [Rule]
    static Facts<HasCarried> Carried(Table<IsStep> all) =>
        from one in all where one.Step.Kind is NodeKind.Number or NodeKind.RunningTotal or NodeKind.SolveSequence || Generalizing.IsTree(one.Step.Kind) select new HasCarried(one.Step);

    [Rule] static Facts<HasCarried> CarriedBefore(Table<IsStep> all) => from one in all where Generalizing.HasInput(one.Step) from input in one.Step.First where input.HasCarried select new HasCarried(one.Step);
}

[Repeat(BoundedBy = "how many keys an order has")]
static class Matching
{
    /// <summary>More keys than an order has.</summary>
    const int MostMatched = 1 << 20;

    [Rule] static Facts<OrderMatches> Nothing(Table<Ordered> all) => from one in all select new OrderMatches(one.By, 0, 0);

    [Rule]
    static Facts<OrderMatches> ByRow(Table<OrderMatches> all, Table<OrderedRow> rows, Table<KeyIs> keys) =>
        from one in all
        join row in rows on new { one.By, Number = one.Variables } equals new { row.By, row.Number }
        join key in keys on new { one.By, Number = one.Keys } equals new { key.By, key.Number }
        where key.Plain == row.Variable
        select new OrderMatches(one.By, one.Variables + 1, one.Keys + 1);

    /// <summary>The fact whose rows a variable goes over, if these are in the order of their keys. Facts that are nested in others are not.</summary>
    static Ref<Declared>? FactOf(Ref<Node> variable) => variable.Type is { } type && type.Form == TypeForm.Ref && type.Declared is { } table && table.IsFact && table.Nesting == 0 ? table : null;

    [Rule]
    static Facts<ColumnsMatch> NoColumns(Table<OrderMatches> all, Table<OrderedRow> rows) =>
        from one in all
        join row in rows on new { one.By, Number = one.Variables } equals new { row.By, row.Number }
        where FactOf(row.Variable) is not null
        select new ColumnsMatch(one.By, one.Variables, one.Keys, 0);

    static bool IsColumn(Ref<Node> key, Ref<Node> variable, int column) =>
        key.Kind == NodeKind.ColumnOf && FactOf(variable) is { } fact && key.Declared == fact && column < Ordering.KeyOf(fact) && fact.Columns.At(column) is { } wanted && key.Name == wanted.Name
        && key.First is { } row && row.Plain == variable;

    [Rule]
    static Facts<ColumnsMatch> OneMore(Table<ColumnsMatch> all, Table<OrderedRow> rows, Table<KeyIs> keys) =>
        from one in all
        join row in rows on new { one.By, Number = one.Variable } equals new { row.By, row.Number }
        join key in keys on new { one.By, Number = one.First + one.Columns } equals new { key.By, key.Number }
        where IsColumn(key.Plain, row.Variable, one.Columns)
        select new ColumnsMatch(one.By, one.Variable, one.First, one.Columns + 1);

    [Rule]
    static Facts<OrderMatches> ByColumns(Table<ColumnsMatch> all, Table<OrderedRow> rows) =>
        from one in all
        join row in rows on new { one.By, Number = one.Variable } equals new { row.By, row.Number }
        where FactOf(row.Variable) is { } fact && one.Columns == Ordering.KeyOf(fact)
        let keys = one.First + one.Columns
        where one.Variable < MostMatched && keys >= 0 && keys <= MostMatched
        select new OrderMatches(one.By, one.Variable + 1, keys);
}

/// <summary>Finds the rules that have the general form, how they go through tables, and the repeats that find values.</summary>
[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(byte)],
    Stages = [typeof(Numbering), typeof(Generalizing), typeof(Equating)],
    Outputs = [typeof(IsNotGeneral), typeof(TiledBy), typeof(FindsValues), typeof(Formed), typeof(Dictated)])]
public static partial class GeneralFinding;
