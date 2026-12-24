using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Which values of a repeat are best gone on with first. If no rule can make a better value from the values it reads, the best one of all that
// wait can never be replaced. So with these first, hardly any is gone on with twice (Dijkstra 1959; for many at a time, Meyer and Sanders 2003).
// Whether what is added to a value is ever negative may depend on the rows of a table, which are then looked at once.

/// <summary>Whether larger values of a repeat are better, and whether smaller ones are. Where both are, no value comes first.</summary>
[Fact(Combine.Any)] public readonly partial record struct PrefersLargest(Ref<Together> In);

[Fact(Combine.Any)] public readonly partial record struct PrefersSmallest(Ref<Together> In);

/// <summary>That a rule of a repeat may make a better value than one that it reads, or that values have no order.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasNoPreference(Ref<Together> In);

/// <summary>The value of the fact that a rule makes.</summary>
[Fact(Combine.Only)] public readonly partial record struct ValueMade(Ref<Owner> Rule, Ref<Node> Value);

/// <summary>That the value of a growing fact is part of one.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasGrowingValue(Ref<Node> Node);

/// <summary>That something in it may be missing.</summary>
[Fact(Combine.Any)] public readonly partial record struct MayBeMissing(Ref<Node> Node);

/// <summary>The variables of rows that a value is computed from.</summary>
[Fact(Combine.Union)] public readonly partial record struct ComputedFrom(Ref<Node> Value, Ref<Node> Variable);

[Fact(Combine.Min)] public readonly partial record struct FirstComputedFrom(Ref<Node> Value, Ref<Node> Variable);

[Fact(Combine.Max)] public readonly partial record struct LastComputedFrom(Ref<Node> Value, Ref<Node> Variable);

/// <summary>That an amount is never negative.</summary>
/// <param name="IsAsked">Whether that is only so if no row says otherwise.</param>
[Fact(Combine.Only)] public readonly partial record struct NeverNegative(Ref<Node> Amount, bool IsAsked);

/// <summary>That a value is no better than one that it is computed from.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsNoBetter(Ref<Node> Value);

/// <summary>The growing values that it is no better than.</summary>
[Fact(Combine.Union)] public readonly partial record struct IsNoBetterThan(Ref<Node> Value, Ref<Node> Other);

/// <summary>A repeat for which the amounts are looked at that could be negative.</summary>
/// <param name="First">The number of the first fact that it makes.</param>
[Fact(Combine.Any)] public readonly partial record struct Weighed(Ref<Partition> In, int Step, Ref<Together> Rules, int First);

/// <summary>An amount that could be negative, and the variable of the rows that say so. None if it is always the same.</summary>
[Fact(Combine.Any)] public readonly partial record struct AmountAsked(Ref<Partition> In, Ref<Weighed> Of, Ref<Node> Amount, Ref<Node>? Row);

/// <summary>For whoever records what kernels do: that a kernel that counts goes over some rows with a body.</summary>
[Fact(Combine.Any)] public readonly partial record struct CountedPart(Ref<Partition> In, Label Body, Label Rows);

[Stage(
    Reads = [
        typeof(Partition), typeof(DividedRepeat), typeof(SpreadRepeat), typeof(GrownFact), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(Slot),
        typeof(GrownOf), typeof(StillGrows), typeof(GivenBy)],
    Rules = [typeof(Computing), typeof(Bounding)])]
public static class Preferring
{
    // Whether there is a best value.

    static bool IsOrderedByWord(Ref<Typed> type) =>
        type.Form == TypeForm.Ref
        || (type.Form is TypeForm.Primitive or TypeForm.Named && type.Fields.Count == 0 && type.Primitive is not (Primitive.I64 or Primitive.U64 or Primitive.F32 or Primitive.F64));

    [Rule] static Facts<PrefersLargest> Largest(Table<GrownFact> facts) => from fact in facts.Rows where fact.Fact.Combine == Combining.Max select new PrefersLargest(fact.In);

    [Rule] static Facts<PrefersSmallest> Smallest(Table<GrownFact> facts) => from fact in facts.Rows where fact.Fact.Combine == Combining.Min select new PrefersSmallest(fact.In);

    static bool HasOrder(Ref<Declared> fact) => fact.Combine is Combining.Min or Combining.Max && fact.Nesting == 0 && fact.Columns.At(fact.Keys) is { } value && IsOrderedByWord(value.Type);

    [Rule] static Facts<HasNoPreference> WithoutOrder(Table<GrownFact> facts) => from fact in facts.Rows where !HasOrder(fact.Fact) select new HasNoPreference(fact.In);

    [Rule]
    static Facts<ValueMade> Values(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.Emit from fact in part.Of.GrownOf where part.Place == fact.Fact.Keys select new ValueMade(part.Of.Owner, part.Part);

    [Rule]
    static Facts<HasNoPreference> MayImprove(Table<ValueMade> values) => from one in values where one.Rule.Root.StillGrows && !one.Value.IsNoBetter select new HasNoPreference(one.Rule.In);

    // Every value that a rule reads must be one that its result is no better than.
    [Rule]
    static Facts<HasNoPreference> ReadsOthers(Table<Node> nodes) =>
        from node in nodes.Rows where Computing.IsGrowingValue(node) from value in node.Owner.ValueMade where !value.IsNoBetterThan.Contains(node) select new HasNoPreference(node.Owner.In);

    [Rule] static Facts<FirstComputedFrom> First(Table<ComputedFrom> all) => from one in all select new FirstComputedFrom(one.Value, one.Variable);

    [Rule] static Facts<LastComputedFrom> Last(Table<ComputedFrom> all) => from one in all select new LastComputedFrom(one.Value, one.Variable);

    static bool HasNoSign(Primitive kind) => kind is Primitive.U8 or Primitive.U16 or Primitive.U32 or Primitive.U64;

    static bool IsGrown(Ref<Node> variable) => variable.GivenBy is { } relation && relation.Kind == NodeKind.Scan && relation.GrownOf is not null;

    /// <summary>Whether a value is said by one row of a table at most, and that never changes.</summary>
    static bool IsOfOneRow(Ref<Node> amount) =>
        amount.FirstComputedFrom is not { } first || (amount.LastComputedFrom is { } last && first == last && first.Type is { } type && type.Form == TypeForm.Ref && !IsGrown(first));

    [Rule]
    static Facts<NeverNegative> Amounts(Table<Node> nodes) =>
        from node in nodes.Rows
        where Computing.AddsAmount(node)
        from amount in node.Second
        from type in amount.Type
        where type.Form == TypeForm.Primitive && !amount.HasGrowingValue && (HasNoSign(type.Primitive) || (!amount.MayBeMissing && IsOfOneRow(amount)))
        select new NeverNegative(amount, !HasNoSign(type.Primitive));

    // The commands.

    static bool IsPreferred(Ref<DividedRepeat> repeat) =>
        repeat.In.Target == Target.Cpu && !repeat.Rules.HasNoPreference && !(repeat.Rules.PrefersLargest && repeat.Rules.PrefersSmallest);

    static Time PrefersAt(Ref<DividedRepeat> repeat) => new(repeat.Step, Repeating.Loop(repeat.Step), Times.BeforeNodes(6, 0, 0));

    [Rule]
    static Facts<Command> Prefers(Table<DividedRepeat> repeats) => from repeat in repeats.Rows where IsPreferred(repeat) select new Command(repeat.In, PrefersAt(repeat), CommandKind.Prefer, null);

    [Rule]
    static Facts<Argument> Preferred(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows
        where IsPreferred(repeat)
        from fact in repeat.Grows.Rows
        from slot in repeat.In.Slots.Part(0, Repeating.AboutRowsOf(fact.Fact) is not null ? 3 : 2).Rows
        select new Argument(
            repeat.In, PrefersAt(repeat), slot.Number == 0 ? Parameter.PreferFacts : Parameter.PreferLists, 0, 0, 2 * fact.Number + slot.Number + 1,
            slot.Number == 0 ? Hand.Grown(fact.Number) : Hand.Column(Repeating.Made(fact, slot.Number == 1 ? Parameter.MergeNew : Parameter.MergeChanged, 0)), null);

    /// <summary>The count of rows whose amount is negative, so that a value may improve after all.</summary>
    /// <param name="first">The number of the first fact that the repeat makes.</param>
    internal static Label Improving(int first) => new(Parameter.Total, Times.AfterNodes(3, first, 0), 0);

    [Rule]
    static Facts<Argument> HowPreferred(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows
        where IsPreferred(repeat)
        from slot in repeat.In.Slots.Part(0, 2).Rows
        select new Argument(
            repeat.In, PrefersAt(repeat), slot.Number == 0 ? Parameter.PreferIsLargest : Parameter.PreferImproving, 0, 0, 0,
            slot.Number == 0 ? Hand.Flag(repeat.Rules.PrefersLargest) : Hand.Count(Improving(repeat.Grows.At(0) is { } first ? first.Number : 0)), null);

    // The rows of all amounts that could be negative are looked at in one kernel.

    [Rule]
    static Facts<Weighed> Weighing(Table<DividedRepeat> repeats) =>
        from repeat in repeats.Rows where IsPreferred(repeat) from first in repeat.Grows.At(0) select new Weighed(repeat.In, repeat.Step, repeat.Rules, first.Number);

    [Rule]
    static Facts<Weighed> Spreading(Table<SpreadRepeat> repeats) =>
        from repeat in repeats.Rows
        where repeat.In.Target == Target.Cpu && !repeat.Rules.HasNoPreference && repeat.Rules.PrefersLargest != repeat.Rules.PrefersSmallest
        from first in repeat.Grows.At(0)
        select new Weighed(repeat.In, repeat.Step, repeat.Rules, first.Number);

    [Rule]
    static Facts<AmountAsked> Asked(Table<Weighed> repeats, Table<NeverNegative> amounts) =>
        from repeat in repeats.Rows
        join one in amounts on repeat.Rules equals one.Amount.Owner.In
        where one.IsAsked
        select new AmountAsked(repeat.In, repeat, one.Amount, one.Amount.FirstComputedFrom);

    static Time CountsAt(Ref<Weighed> repeat) => new(repeat.Step, Times.AfterNodes(2, repeat.First, 0), 0);

    static Label RowsOf(Ref<Node>? variable) => variable is { } row && row.Type is { } type && type.Declared is { } table ? new(Parameter.TableRows, table.Number, 0) : Labels.One();

    static Label AllRows(Ref<Weighed> repeat) => new(Parameter.Total, Times.AfterNodes(2, repeat.First, 0), 0);

    [Rule] static Facts<Command> Counts(Table<AmountAsked> asked) => from one in asked select new Command(one.In, CountsAt(one.Of), CommandKind.Count, null);

    static Handed ArgumentOf(Ref<Weighed> repeat, int number) => number switch
    {
        0 => Hand.Kernel(KernelForm.Count, new Label(Parameter.CountKernel, CountsAt(repeat).At, 0)),
        1 => Hand.Count(AllRows(repeat)),
        2 => Hand.ColumnsRead(),
        3 => Hand.CountsRead(),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    [Rule]
    static Facts<Argument> Counted(Table<AmountAsked> asked) =>
        from one in asked from slot in one.In.Slots.Part(0, 5).Rows select new Argument(one.In, CountsAt(one.Of), Parameter.CountKernel + slot.Number, 0, 0, 0, ArgumentOf(one.Of, slot.Number), null);

    [Rule]
    static Facts<Argument> Results(Table<AmountAsked> asked) =>
        from one in asked select new Argument(one.In, CountsAt(one.Of), Parameter.CountResults, 0, 0, one.Amount.Number + 1, Hand.NewCount(), null);

    [Rule]
    static Facts<CountedPart> Parts(Table<AmountAsked> asked) =>
        from one in asked select new CountedPart(one.In, new Label(Parameter.CountKernel, CountsAt(one.Of).At, one.Amount.Number + 1), RowsOf(one.Row));

    [Rule]
    static Facts<Doing> IsNegative(Table<AmountAsked> asked) =>
        from one in asked
        select new Doing(one.In, new Label(Parameter.CountKernel, CountsAt(one.Of).At, one.Amount.Number + 1), 0, Task.GiveIsNegative, one.Amount, one.Row is { } row ? row.Number : -1);

    // Before that how many rows there are, and after it how many were found.

    static Time TalliesAt(Ref<AmountAsked> one, bool isAfter) => new(one.Of.Step, isAfter ? Times.AfterNodes(3, one.Amount.Number, 0) : Times.Of(one.Amount.Number, 0), 0);

    [Rule]
    static Facts<Command> Tallies(Table<AmountAsked> asked) =>
        from one in asked.Rows from slot in one.In.Slots.Part(0, 2).Rows select new Command(one.In, TalliesAt(one, slot.Number > 0), CommandKind.Tally, null);

    [Rule]
    static Facts<Argument> Tallied(Table<AmountAsked> asked) =>
        from one in asked.Rows
        from slot in one.In.Slots.Part(0, 4).Rows
        let isAfter = slot.Number >= 2
        select new Argument(
            one.In, TalliesAt(one, isAfter), Parameter.TallyTotal + (slot.Number & 1), 0, 0, 0,
            Hand.Count(
                (slot.Number & 1) == 0 ? (isAfter ? Improving(one.Of.First) : AllRows(one.Of))
                : isAfter ? new Label(Parameter.CountResults, CountsAt(one.Of).At, one.Amount.Number + 1) : RowsOf(one.Row)), null);
}

[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class Computing
{
    /// <summary>Whether something is the value of a growing fact.</summary>
    internal static bool IsGrowingValue(Ref<Node> node) => node.GrownOf is not null && (node.Kind == NodeKind.FactOf || (node.Kind == NodeKind.ColumnOf && IsValue(node)));

    static bool IsValue(Ref<Node> column) => column.Declared is { } table && table.Columns.At(table.Keys) is { } value && value.Name == column.Name;

    /// <summary>What a variable stands for that a relation names, or takes from an optional.</summary>
    internal static Ref<Node>? NamedBy(Ref<Node> relation) => relation.Kind == NodeKind.Let ? relation.Third : relation.Kind == NodeKind.Present ? relation.Second : null;

    /// <summary>Whether the values of a rule are better if they are larger.</summary>
    static bool IsLargest(Ref<Node> node) => node.Owner.Root.Second is { } output && output.Declared is { } fact && fact.Combine == Combining.Max;

    /// <summary>Whether something only makes its first part worse, as long as its second one is not negative.</summary>
    internal static bool AddsAmount(Ref<Node> node) =>
        node.Kind == NodeKind.Binary && node.Owner.In.IsRepeat && (BinaryKind)node.Operator == (IsLargest(node) ? BinaryKind.SubtractSaturating : BinaryKind.AddSaturating);

    /// <summary>Whether it is the worse of its two parts.</summary>
    internal static bool IsWorseOfTwo(Ref<Node> node) => node.Kind == NodeKind.Binary && (BinaryKind)node.Operator == (IsLargest(node) ? BinaryKind.Min : BinaryKind.Max);

    static bool IsInRepeat(Ref<Node> node) => node.Kind <= NodeKind.SetIsUnknown && node.Owner.In.IsRepeat;

    [Rule] static Facts<HasGrowingValue> Itself(Table<Node> nodes) => from node in nodes.Rows where IsGrowingValue(node) select new HasGrowingValue(node);

    [Rule] static Facts<HasGrowingValue> ByParts(Table<Inside> parts) => from part in parts.Rows where IsInRepeat(part.Of) && part.Part.HasGrowingValue select new HasGrowingValue(part.Of);

    [Rule]
    static Facts<HasGrowingValue> ByNames(Table<GivenBy> variables) => from one in variables from value in NamedBy(one.Relation) where value.HasGrowingValue select new HasGrowingValue(one.Variable);

    [Rule] static Facts<MayBeMissing> Optionals(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.ValueOf && node.Owner.In.IsRepeat select new MayBeMissing(node);

    [Rule] static Facts<MayBeMissing> Taken(Table<GivenBy> variables) => from one in variables where one.Relation.Kind == NodeKind.Present select new MayBeMissing(one.Variable);

    [Rule] static Facts<MayBeMissing> MissingParts(Table<Inside> parts) => from part in parts.Rows where IsInRepeat(part.Of) && part.Part.MayBeMissing select new MayBeMissing(part.Of);

    [Rule]
    static Facts<MayBeMissing> MissingNames(Table<GivenBy> variables) => from one in variables from value in NamedBy(one.Relation) where value.MayBeMissing select new MayBeMissing(one.Variable);

    [Rule] static Facts<ComputedFrom> Rows(Table<GivenBy> variables) => from one in variables where NamedBy(one.Relation) is null select new ComputedFrom(one.Variable, one.Variable);

    [Rule]
    static Facts<ComputedFrom> OfNames(Table<GivenBy> variables) => from one in variables from value in NamedBy(one.Relation) from variable in value.ComputedFrom select new ComputedFrom(one.Variable, variable);

    [Rule] static Facts<ComputedFrom> OfParts(Table<Inside> parts) => from part in parts.Rows where IsInRepeat(part.Of) from variable in part.Part.ComputedFrom select new ComputedFrom(part.Of, variable);
}

[Repeat(BoundedBy = "how deep expressions are nested and variables follow each other")]
static class Bounding
{
    /// <summary>Whether a value is no better than a part of it that is no better than something.</summary>
    static bool PassesOn(Ref<Inside> part) =>
        (part.Of.Kind is NodeKind.ValueOf or NodeKind.Some && part.Role == 0)
        || Computing.IsWorseOfTwo(part.Of)
        || (part.Role == 0 && Computing.AddsAmount(part.Of) && part.Of.Second is { } amount && amount.NeverNegative is not null);

    /// <summary>The same for the values that it is bounded by.</summary>
    static bool IsBound(Ref<Inside> part) =>
        (part.Of.Kind is NodeKind.ValueOf or NodeKind.Some && part.Role == 0)
        || (part.Of.Kind == NodeKind.Binary
            && ((BinaryKind)part.Of.Operator is BinaryKind.Min or BinaryKind.Max || (part.Role == 0 && (BinaryKind)part.Of.Operator is BinaryKind.AddSaturating or BinaryKind.SubtractSaturating)));

    [Rule] static Facts<IsNoBetter> Itself(Table<Node> nodes) => from node in nodes.Rows where Computing.IsGrowingValue(node) select new IsNoBetter(node);

    [Rule]
    static Facts<IsNoBetter> ByNames(Table<GivenBy> variables) => from one in variables from value in Computing.NamedBy(one.Relation) where value.IsNoBetter select new IsNoBetter(one.Variable);

    [Rule] static Facts<IsNoBetter> ByParts(Table<Inside> parts) => from part in parts.Rows where part.Part.IsNoBetter && PassesOn(part) select new IsNoBetter(part.Of);

    [Rule] static Facts<IsNoBetterThan> ThanItself(Table<Node> nodes) => from node in nodes.Rows where Computing.IsGrowingValue(node) select new IsNoBetterThan(node, node);

    [Rule]
    static Facts<IsNoBetterThan> ThanNames(Table<GivenBy> variables) =>
        from one in variables from value in Computing.NamedBy(one.Relation) from other in value.IsNoBetterThan select new IsNoBetterThan(one.Variable, other);

    [Rule] static Facts<IsNoBetterThan> ThanParts(Table<Inside> parts) => from part in parts.Rows where IsBound(part) from other in part.Part.IsNoBetterThan select new IsNoBetterThan(part.Of, other);
}
