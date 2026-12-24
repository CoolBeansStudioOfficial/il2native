using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The bodies of the kernels of a repeat whose facts linked rows have together. See Uniting.cs.

/// <summary>A node of the rule that hands the fact on whose value depends on the fact.</summary>
[Fact(Combine.Any)] public readonly partial record struct UnitedReads(Ref<Node> Node);

/// <summary>A step of the rule that hands the fact on. The one next to its output has depth 0, so those with more are done first.</summary>
[Fact(Combine.Min)] public readonly partial record struct UnitedStep(Ref<UnitedRepeat> Of, Ref<Node> Relation, int Depth);

/// <summary>What has to hold for a row of the links to count, apart from what says that there is something to hand on.</summary>
[Fact(Combine.Any)] public readonly partial record struct UnitedConjunct(Ref<UnitedRepeat> Of, Ref<Node> Step, Ref<Node> Is);

[Repeat(BoundedBy = "how deep rules are")]
static class UnitedOpening
{
    [Rule]
    static Facts<UnitedReads> OfFacts(Table<Node> nodes, Table<UnitedRepeat> repeats) =>
        from repeat in repeats.Rows
        join node in nodes.Rows on repeat.There equals node.Owner
        where node.Kind == NodeKind.FactOf && node.GrownOf is not null
        select new UnitedReads(node);

    [Rule] static Facts<UnitedReads> InParts(Table<Inside> parts) => from part in parts.Rows where !Shaping.IsRelation(part.Of.Kind) && part.Part.UnitedReads select new UnitedReads(part.Of);

    [Rule] static Facts<UnitedReads> Names(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let && node.Third is { } value && value.UnitedReads from variable in node.Second select new UnitedReads(variable);

    [Rule]
    static Facts<UnitedReads> Insides(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Present && node.Second is { } optional && optional.UnitedReads from variable in node.Third select new UnitedReads(variable);
}

[Repeat(BoundedBy = "how deep rules are")]
static class UnitedSteps
{
    internal static bool IsStep(Ref<Node> relation) => relation.Kind is NodeKind.Filter or NodeKind.Let or NodeKind.Present;

    [Rule]
    static Facts<UnitedStep> Last(Table<UnitedRepeat> repeats) =>
        from one in repeats.Rows from rows in one.There.Root.First where IsStep(rows) select new UnitedStep(one, rows, 0);

    [Rule]
    static Facts<UnitedStep> Before(Table<UnitedStep> all) =>
        from one in all.Rows from input in one.Relation.First where IsStep(input) select new UnitedStep(one.Of, input, Arithmetic.AddSaturating(one.Depth, 1));

    internal static bool IsBoth(Ref<Node> node) => node.Kind == NodeKind.Binary && (BinaryKind)node.Operator == BinaryKind.And;

    [Rule]
    static Facts<UnitedConjunct> Filters(Table<UnitedStep> all) =>
        from one in all.Rows where one.Relation.Kind == NodeKind.Filter from condition in one.Relation.Second select new UnitedConjunct(one.Of, one.Relation, condition);

    [Rule]
    static Facts<UnitedConjunct> Parts(Table<UnitedConjunct> all, Table<Inside> parts) =>
        from one in all.Rows where IsBoth(one.Is) join part in parts.Rows on one.Is equals part.Of select new UnitedConjunct(one.Of, one.Step, part.Part);
}

/// <summary>Finds what a rule that hands a fact on asks of its links.</summary>
[Stage(Reads = [typeof(UnitedRepeat), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(GrownFact), typeof(GrownOf), typeof(byte), typeof(Slot)],
    Rules = [typeof(UnitedOpening), typeof(UnitedSteps)])]
public static class UnitedReading;

/// <summary>Says what the kernels of such a repeat do.</summary>
[Stage(
    Reads = [
        typeof(UnitedRepeat), typeof(UniteCommand), typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(GrownFact),
        typeof(Slot), typeof(byte), typeof(GrownOf), typeof(UnitedReads), typeof(UnitedStep), typeof(UnitedConjunct)])]
public static class UnitedTelling
{
    // What is computed, by its role.
    const int Group = 1, Own = 2, Key = 3, Found = 4, Row = 5;

    // The steps of the rule that hands on come before the row is stored. Deeper ones come first.
    const int Deepest = 1000, Stores = 2000;

    static Mark Is(int role) => new(Marks.OfUnited, role);

    static Mark Number(int number) => new(Marks.Literal, number);

    static Label Nowhere() => new(Parameter.RowNumber, 0, 0);

    static Label BodyOf(Ref<UniteCommand> one) => new(Parameter.ApplyKernel, one.At.At, 0);

    static bool HasValue(Ref<UniteCommand> one) => one.In.Fact.Fact.Keys < one.In.Fact.Fact.Columns.Count;

    static bool IsEnd(Ref<UniteCommand> one) => one.What is Unite.From or Unite.To;

    static Label Written(Ref<UniteCommand> one, int part) => Unite.Column(one.What, one.In.Fact.Number, part);

    // The two ends of a link. A link that does not count has none, which the kernel says before it looks at it.

    [Rule]
    static Facts<Binding> Links(Table<UniteCommand> all, Table<Node> nodes) =>
        from one in all.Rows
        where IsEnd(one)
        join scan in nodes.Rows on one.In.There equals scan.Owner
        where scan.Kind == NodeKind.Scan && scan.GrownOf is null
        from row in scan.First
        select new Binding(one.In.In, BodyOf(one), new Moment(0, 0, 0), row, BoundAs.Row, null, Marks.Kernel(), Nowhere());

    [Rule]
    static Facts<Binding> Lets(Table<UniteCommand> all, Table<UnitedStep> steps) =>
        from one in all.Rows
        where IsEnd(one)
        join step in steps.Rows on one.In equals step.Of
        where step.Relation.Kind == NodeKind.Let
        from value in step.Relation.Third
        where !value.UnitedReads
        from variable in step.Relation.Second
        select new Binding(one.In.In, BodyOf(one), new Moment(Deepest - step.Depth, 0, 0), variable, BoundAs.Value, value, Marks.Kernel(), Nowhere());

    [Rule]
    static Facts<Binding> Presents(Table<UniteCommand> all, Table<UnitedStep> steps) =>
        from one in all.Rows
        where IsEnd(one)
        join step in steps.Rows on one.In equals step.Of
        where step.Relation.Kind == NodeKind.Present
        from optional in step.Relation.Second
        where !optional.UnitedReads
        from variable in step.Relation.Third
        select new Binding(one.In.In, BodyOf(one), new Moment(Deepest - step.Depth, 0, 0), variable, BoundAs.Inner, optional, Marks.Kernel(), Nowhere());

    [Rule]
    static Facts<Reckoning> Asked(Table<UniteCommand> all, Table<UnitedConjunct> asked) =>
        from one in all.Rows
        where IsEnd(one)
        join condition in asked.Rows on one.In equals condition.Of
        where !condition.Is.UnitedReads
        select new Reckoning(
            one.In.In, BodyOf(one), new Mark(condition.Is.Number, Marks.Test), Reckoned.Leaf, 0, Nowhere(), Nowhere(), condition.Is, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> Filtered(Table<UniteCommand> all, Table<UnitedConjunct> asked, Table<UnitedStep> steps) =>
        from one in all.Rows
        where IsEnd(one)
        join condition in asked.Rows on one.In equals condition.Of
        where !condition.Is.UnitedReads && !(UnitedSteps.IsBoth(condition.Is))
        join step in steps.Rows on new { condition.Of, Relation = condition.Step } equals new { step.Of, step.Relation }
        select new Happens(
            one.In.In, BodyOf(one), new Moment(Deepest - step.Depth, 1, condition.Is.Number), Happening.Require, 0, Nowhere(), new Mark(condition.Is.Number, Marks.Test), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // What is taken from an optional value has to be there.

    [Rule]
    static Facts<Reckoning> AskedThere(Table<UniteCommand> all, Table<UnitedStep> steps) =>
        from one in all.Rows
        where IsEnd(one)
        join step in steps.Rows on one.In equals step.Of
        where step.Relation.Kind == NodeKind.Present
        from optional in step.Relation.Second
        where !optional.UnitedReads
        select new Reckoning(one.In.In, BodyOf(one), new Mark(optional.Number, Marks.Test), Reckoned.Leaf, 0, Nowhere(), Nowhere(), optional, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> Present(Table<UniteCommand> all, Table<UnitedStep> steps) =>
        from one in all.Rows
        where IsEnd(one)
        join step in steps.Rows on one.In equals step.Of
        where step.Relation.Kind == NodeKind.Present
        from optional in step.Relation.Second
        where !optional.UnitedReads
        select new Happens(
            one.In.In, BodyOf(one), new Moment(Deepest - step.Depth, 1, optional.Number), Happening.Require, 0, Nowhere(), new Mark(optional.Number, Marks.Test), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    /// <summary>The first end is the row whose fact is read, and the second the one that the rule makes a fact about.</summary>
    [Rule]
    static Facts<Reckoning> FromEnd(Table<UniteCommand> all, Table<Node> nodes) =>
        from one in all.Rows
        where one.What == Unite.From
        join read in nodes.Rows on one.In.There equals read.Owner
        where read.Kind == NodeKind.FactOf && read.GrownOf is not null
        from row in read.First
        select new Reckoning(one.In.In, BodyOf(one), Is(Row), Reckoned.Leaf, 0, Nowhere(), Nowhere(), row, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> ToEnd(Table<UniteCommand> all, Table<Inside> parts) =>
        from one in all.Rows
        where one.What == Unite.To
        from output in one.In.There.Root.Second
        join part in parts.Rows on output equals part.Of
        where part.Place == 0
        select new Reckoning(one.In.In, BodyOf(one), Is(Row), Reckoned.Leaf, 0, Nowhere(), Nowhere(), part.Part, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> End(Table<UniteCommand> all) =>
        from one in all.Rows where IsEnd(one) select new Happens(
            one.In.In, BodyOf(one), new Moment(Stores, 0, 0), Happening.Put, 0, Written(one, 1), Is(Row), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // What each group has before anything is known of it.

    static Mark Beginning(Ref<UniteCommand> one) => Number(one.In.Fact.Fact.Combine is Combining.Min or Combining.All ? -1 : 0);

    [Rule]
    static Facts<Happens> Nothing(Table<UniteCommand> all) =>
        from one in all.Rows where one.What == Unite.Start select new Happens(
            one.In.In, BodyOf(one), new Moment(0, 0, 0), Happening.Give, 0, Nowhere(), Number(0), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> NoValue(Table<UniteCommand> all) =>
        from one in all.Rows
        where one.What == Unite.Start && HasValue(one)
        select new Happens(
            one.In.In, BodyOf(one), new Moment(0, 1, 0), Happening.Give, 0, Nowhere(), Beginning(one), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    // The group of the row that the kernel is at, or of the one that a column has.

    static Label Groups(Ref<UniteCommand> one) => Unite.GroupOf(one.In.Fact.Number);

    static Label Made(Ref<UniteCommand> one, int column) => new(Parameter.AtHandColumn, one.In.Fact.Fact.Number, Labels.PartOf(column, 0));

    [Rule]
    static Facts<Reckoning> Keys(Table<UniteCommand> all) =>
        from one in all.Rows
        where one.What is Unite.Earlier or Unite.Values
        select new Reckoning(
            one.In.In, BodyOf(one), Is(Key), Reckoned.Column, 0, one.What == Unite.Earlier ? Made(one, 0) : Unite.IndexOf(one.In.Fact.Number), Nowhere(), null, Marks.Kernel(), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Reckoning> Grouped(Table<UniteCommand> all) =>
        from one in all.Rows
        where one.What is Unite.Earlier or Unite.HasAny or Unite.Values
        select new Reckoning(
            one.In.In, BodyOf(one), Is(Group), Reckoned.Column, 0, Groups(one), Nowhere(), null, one.What == Unite.HasAny ? Marks.Kernel() : Is(Key), Marks.Kernel(), Marks.Kernel());

    // What earlier rules give goes to the place of the group.

    [Rule]
    static Facts<Happens> Given(Table<UniteCommand> all) =>
        from one in all.Rows
        where one.What == Unite.Earlier
        select new Happens(
            one.In.In, BodyOf(one), new Moment(0, 0, 0), Happening.Claim, 0, new Label(Parameter.PlaceIsThere, one.In.Fact.Fact.Number, 0), Is(Group), Marks.Kernel(), Marks.Kernel(), null, one.In.Fact.Fact.Columns.At(one.In.Fact.Fact.Keys), Made(one, one.In.Fact.Fact.Keys));

    // Whether a group has anything, and the best that it has.

    [Rule]
    static Facts<Reckoning> Had(Table<UniteCommand> all) =>
        from one in all.Rows
        where one.What == Unite.HasAny
        select new Reckoning(one.In.In, BodyOf(one), Is(Found), Reckoned.Column, 0, Unite.Column(Unite.Start, one.In.Fact.Number, 1), Nowhere(), null, Is(Group), Marks.Kernel(), Marks.Kernel());

    [Rule]
    static Facts<Happens> Has(Table<UniteCommand> all) =>
        from one in all.Rows where one.What == Unite.HasAny select new Happens(
            one.In.In, BodyOf(one), new Moment(0, 0, 0), Happening.Give, 0, Nowhere(), Is(Found), Marks.Kernel(), Marks.Kernel(), null, null, Nowhere());

    [Rule]
    static Facts<Happens> Best(Table<UniteCommand> all) =>
        from one in all.Rows
        where one.What == Unite.Values
        select new Happens(
            one.In.In, BodyOf(one), new Moment(0, 0, 0), Happening.GiveBest, 0, Unite.Column(Unite.Start, one.In.Fact.Number, 2), Is(Group), Marks.Kernel(), Marks.Kernel(), null, one.In.Fact.Fact.Columns.At(one.In.Fact.Fact.Keys), Nowhere());
}
