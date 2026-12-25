using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>That something reads a fact: by going over it, or by asking for the fact of a row or for a column of it.</summary>
[Fact(Combine.Union)] public readonly partial record struct ReadsFact(Ref<Node> Node, Ref<Declared> Fact);

/// <summary>That an expression mentions the row that a scan goes over, itself or through a name.</summary>
[Fact(Combine.Union)] public readonly partial record struct MentionsRow(Ref<Node> Node, Ref<Node> Variable);

/// <summary>That an expression asks a fact for something at another row than one that a variable names.</summary>
[Fact(Combine.Union)] public readonly partial record struct AsksFact(Ref<Node> Node, Ref<Declared> Fact);

/// <summary>A relation, and the one that is left of it after the names that it defines.</summary>
[Fact(Combine.Only)] public readonly partial record struct AfterNames(Ref<Node> Relation, Ref<Node> Is);

/// <summary>The rules of a repeat that read a fact, the first and the last of them by their places.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstReader(Ref<Together> Rules, Ref<Declared> Fact, int Place);

[Fact(Combine.Max)] public readonly partial record struct LastReader(Ref<Together> Rules, Ref<Declared> Fact, int Place);

/// <summary>The value that a variable is a name for.</summary>
[Fact(Combine.Only)] public readonly partial record struct ClosingName(Ref<Node> Variable, Ref<Node> Value);

/// <summary>What a name stands for in the end.</summary>
[Fact(Combine.Only)] public readonly partial record struct ClosingValue(Ref<Node> Name, Ref<Node> Is);

/// <summary>That a join is on more than one key.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasSecondKey(Ref<Node> Join);

/// <summary>That a side of a join does more than give names to what it finds.</summary>
[Fact(Combine.Union)] public readonly partial record struct IsFiltered(Ref<Node> Join, int Side);

/// <summary>A repeat that could be a closure: it makes one fact of two numbers, and one rule reads it, which joins it with something on one key.</summary>
[Fact(Combine.Only)] public readonly partial record struct Closable(Ref<Partition> In, int Step, Ref<Owner> Rule, Ref<Declared> Fact, Ref<Node> Join);

/// <summary>
/// A closure among the repeats: facts of two numbers, of which the rule only ever goes on from the second one along links. A device can then also
/// find for each place which starts lead there, for many starts at a time.
/// </summary>
/// <param name="Kept">Which column of the fact stays the same, and the start is.</param>
/// <param name="Side">Which of the join's sides the links are.</param>
/// <param name="From">Where each link begins, which is its key.</param>
/// <param name="To">Where it leads: what the rule gives for the other column.</param>
/// <param name="IsKeptSigned">Whether a column's number has a sign, which is turned so that its order is that of the number without one.</param>
[Fact(Combine.Only)] public readonly partial record struct Closure(
    Ref<Partition> In, int Step, int Kept, int Side, Ref<Owner> Rule, Ref<Node> Join, Ref<Node> From, Ref<Node> To, bool IsKeptSigned, bool IsMovedSigned, ClosureAt At);

/// <summary>Where a closure is found: before the loop of its repeat, inside the kernel that does its parts, or in the rounds like all else.</summary>
public enum ClosureAt { InRounds, BeforeLoop, InFlow }

/// <summary>The names that lets give, before what follows them asks which there are not.</summary>
[Stage(Reads = [typeof(Node)])]
public static class ClosingNames
{
    [Rule]
    static Facts<ClosingName> Names(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let from variable in node.Second from value in node.Third select new ClosingName(variable, value);
}

[Repeat(BoundedBy = "how deep rules are")]
static class ReachingFacts
{
    [Rule]
    static Facts<ReadsFact> Itself(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind is NodeKind.Scan or NodeKind.FactOf or NodeKind.ColumnOf from fact in node.Declared select new ReadsFact(node, fact);

    [Rule]
    static Facts<ReadsFact> ByParts(Table<Inside> parts, Table<ReadsFact> found) =>
        from part in parts.Rows join one in found on part.Part equals one.Node select new ReadsFact(part.Of, one.Fact);

    [Rule] static Facts<ClosingValue> Ended(Table<ClosingName> names) => from name in names where name.Value.ClosingName is null select new ClosingValue(name.Variable, name.Value);

    [Rule] static Facts<ClosingValue> Followed(Table<ClosingName> names, Table<ClosingValue> found) => from name in names join one in found on name.Value equals one.Name select new ClosingValue(name.Variable, one.Is);

    [Rule]
    static Facts<MentionsRow> Rows(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Scan from row in node.First select new MentionsRow(row, row);

    [Rule]
    static Facts<MentionsRow> ByNames(Table<ClosingName> names, Table<MentionsRow> found) =>
        from name in names join one in found on name.Value equals one.Node select new MentionsRow(name.Variable, one.Variable);

    [Rule]
    static Facts<MentionsRow> ByPartsOfRows(Table<Inside> parts, Table<MentionsRow> found) =>
        from part in parts.Rows join one in found on part.Part equals one.Node where part.Of.Kind <= NodeKind.SetIsUnknown select new MentionsRow(part.Of, one.Variable);

    [Rule]
    static Facts<AsksFact> Asked(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.FactOf || (node.Kind == NodeKind.ColumnOf && node.First is { } row && row.Kind != NodeKind.Local)
        from fact in node.Declared
        select new AsksFact(node, fact);

    [Rule]
    static Facts<AsksFact> AskedByNames(Table<ClosingName> names, Table<AsksFact> found) =>
        from name in names join one in found on name.Value equals one.Node select new AsksFact(name.Variable, one.Fact);

    [Rule]
    static Facts<AsksFact> AskedByParts(Table<Inside> parts, Table<AsksFact> found) =>
        from part in parts.Rows join one in found on part.Part equals one.Node where part.Of.Kind <= NodeKind.SetIsUnknown select new AsksFact(part.Of, one.Fact);

    [Rule]
    static Facts<AfterNames> Ends(Table<Node> nodes) => from node in nodes.Rows where node.Kind is NodeKind.Join select new AfterNames(node, node);

    [Rule]
    static Facts<AfterNames> Past(Table<Node> nodes, Table<AfterNames> found) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Let
        from input in node.First
        join one in found on input equals one.Relation
        select new AfterNames(node, one.Is);
}

[Stage(
    Reads = [
        typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(GrownFact), typeof(FactIn), typeof(DividedRepeat), typeof(SideStep), typeof(ClosingName)],
    Rules = [typeof(ReachingFacts)])]
public static class Closing
{
    /// <summary>Whether two values are the same if and only if what is stored of them is, in 32 bits.</summary>
    static bool IsOneNumber(Ref<Typed> type) =>
        type.Form == TypeForm.Ref || (type.Primitive is Primitive.I32 or Primitive.U32 && (type.Form == TypeForm.Primitive || (type.Form == TypeForm.Named && type.Fields.At(0) is null)));

    static bool IsSigned(Ref<Typed> type) => type.Form != TypeForm.Ref && type.Primitive == Primitive.I32;

    static bool IsPair(Ref<Declared> fact) =>
        fact.Columns.At(1) is not null && fact.Columns.At(2) is null && fact.Limit == 0 && fact.Nesting == 0 && fact.Combine != Combining.Union && fact.Keys == 2 &&
        fact.Columns.At(0) is { } one && IsOneNumber(one.Type) && fact.Columns.At(1) is { } two && IsOneNumber(two.Type);

    [Rule]
    static Facts<FirstReader> First(Table<DividedRepeat> repeats, Table<Owner> owners, Table<ReadsFact> reads) =>
        from repeat in repeats.Rows
        join rule in owners.Rows on repeat.Rules equals rule.In
        join read in reads on rule.Root equals read.Node
        select new FirstReader(repeat.Rules, read.Fact, rule.Root.Number);

    [Rule]
    static Facts<LastReader> Last(Table<DividedRepeat> repeats, Table<Owner> owners, Table<ReadsFact> reads) =>
        from repeat in repeats.Rows
        join rule in owners.Rows on repeat.Rules equals rule.In
        join read in reads on rule.Root equals read.Node
        select new LastReader(repeat.Rules, read.Fact, rule.Root.Number);

    [Rule] static Facts<HasSecondKey> Second(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.Join && part.Role == 2 && part.Place == 1 select new HasSecondKey(part.Of);

    [Rule]
    static Facts<IsFiltered> Filtered(Table<SideStep> steps) => from one in steps where one.Step.Kind != NodeKind.Let select new IsFiltered(one.User, one.Number);

    [Rule]
    static Facts<Closable> Candidates(Table<DividedRepeat> repeats, Table<FactIn> facts, Table<Owner> owners, Table<FirstReader> first, Table<LastReader> last, Table<AfterNames> bottoms) =>
        from repeat in repeats.Rows
        where repeat.In.Target != Target.WebGpu && repeat.Grows.At(1) is null
        from grown in repeat.Grows.At(0)
        let fact = grown.Fact
        where IsPair(fact)
        join made in facts.Rows on new { repeat.In, Fact = fact } equals new { made.In, made.Fact }
        where made.Way == FinishingWay.Sorted && made.Last == repeat.Step + 1
        join one in first on new { repeat.Rules, Fact = fact } equals new { one.Rules, one.Fact }
        join other in last on new { repeat.Rules, Fact = fact } equals new { other.Rules, other.Fact }
        where one.Place == other.Place
        join rule in owners.Rows on repeat.Rules equals rule.In
        where rule.Root.Number == one.Place
        from rows in rule.Root.First
        join bottom in bottoms on rows equals bottom.Relation
        select new Closable(repeat.In, repeat.Step, rule, fact, bottom.Is);

    /// <summary>What an expression is that may only be a name.</summary>
    static Ref<Node> Behind(Ref<Node> node) => node.ClosingValue is { } value ? value : node;

    /// <summary>Whether something is a column of the row that a scan goes over.</summary>
    static bool IsColumnOf(Ref<Node> node, Ref<Node> scan, Ref<Declared> fact, int column) =>
        node.Kind == NodeKind.ColumnOf && node.Declared == fact && node.First is { } row && scan.First is { } own && Behind(row) == own &&
        fact.Columns.At(column) is { } field && node.Name == field.Name;

    [Rule]
    static Facts<Closure> Closures(Table<Closable> all, Table<Inside> parts, Table<ReadsFact> reads) =>
        from one in all
        join side in parts.Rows on one.Join equals side.Of
        where side.Role < 2
        let s = side.Role
        let known = side.Part
        where known.Kind == NodeKind.Scan && known.Declared == one.Fact && !one.Join.HasSecondKey
        join links in parts.Rows on new { Of = one.Join, Role = 1 - s } equals new { links.Of, links.Role }
        where !links.Part.ReadsFact.Contains(one.Fact)
        join atKey in parts.Rows on new { Of = one.Join, Role = 2 + s } equals new { atKey.Of, atKey.Role }
        join linkKey in parts.Rows on new { Of = one.Join, Role = 3 - s } equals new { linkKey.Of, linkKey.Role }
        where linkKey.Part.Type is { } keyed && IsOneNumber(keyed)
        from output in one.Rule.Root.Second
        join moved in parts.Rows on output equals moved.Of
        join kept in parts.Rows on output equals kept.Of
        where kept.Place == 1 - moved.Place && IsColumnOf(Behind(atKey.Part), known, one.Fact, moved.Place) &&
            IsColumnOf(Behind(kept.Part), known, one.Fact, kept.Place) &&
            !moved.Part.AsksFact.Contains(one.Fact) && known.First is { } row && !moved.Part.MentionsRow.Contains(row) && !one.Join.IsFiltered.Contains(s)
        from keptField in one.Fact.Columns.At(kept.Place)
        from movedField in one.Fact.Columns.At(moved.Place)
        select new Closure(one.In, one.Step, kept.Place, s, one.Rule, one.Join, linkKey.Part, moved.Part, IsSigned(keptField.Type), IsSigned(movedField.Type),
            one.In.Target == Target.Cpu ? ClosureAt.BeforeLoop : one.In.Target == Target.Cuda ? ClosureAt.InFlow : ClosureAt.InRounds);
}
