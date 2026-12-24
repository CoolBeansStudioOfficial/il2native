using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Parallel;

namespace Canopy.Compiler.Rules;

// A join of two tables goes over the rows of the first in their order, and finds those of the second by buckets. If each bucket has its rows in
// order, which the card sees to where it is asked, the pairs come in the order of the first row and then of the second, each once. A fact of
// such pairs is in order already, so that nothing has to be sorted, divided or taken.

/// <summary>That a relation gives each pair of rows of two tables at most once, in the order of the first and then of the second, by a join.</summary>
[Fact(Combine.Any)] public readonly partial record struct PairsOnce(Ref<Node> Relation, Ref<Node> First, Ref<Node> Second, Ref<Node> Join);

/// <summary>That the table of a fact is what one rule makes, which is such pairs.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsInOrder(Ref<FactIn> Fact);

/// <summary>A join whose second side has to have the rows of each bucket in order.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOrderedJoin(Ref<Partition> In, Ref<Node> Join);

[Repeat(BoundedBy = "how deep rules are")]
static class PassingPairs
{
    [Rule]
    static Facts<PairsOnce> Joined(Table<Node> nodes, Table<Inside> parts, Table<RowsOnce> rows) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Join
        from input in node.First
        where !input.MovesRows
        join one in rows on input equals one.Relation
        join part in parts.Rows on node equals part.Of
        where part.Role == 1 && part.Place == 0 && !part.Part.MovesRows
        join other in rows on part.Part equals other.Relation
        select new PairsOnce(node, one.Row, other.Row, node);

    [Rule]
    static Facts<PairsOnce> Passed(Table<Node> nodes, Table<PairsOnce> known) =>
        from node in nodes.Rows where OnceSteps.IsStep(node.Kind) && !OnceSteps.Orders(node.Kind) from input in node.First join one in known on input equals one.Relation select new PairsOnce(node, one.First, one.Second, one.Join);
}

/// <summary>A fact of pairs, and the join that makes them.</summary>
[Fact(Combine.Any)] public readonly partial record struct PairsMade(Ref<FactIn> Fact, Ref<Node> Join);

/// <summary>That the table of a fact would be in order if one rule made pairs of rows for it in order.</summary>
[Fact(Combine.Any)] public readonly partial record struct CanBeInOrder(Ref<FactIn> Fact);

[Fact(Combine.Any)] public readonly partial record struct RuleGives(Ref<FactIn> Fact, Ref<Node> Relation, Ref<Node> Output);

public static class OrderedPairs
{
    // Only CUDA's buckets can be put in order so far. What one rule makes of a fact that nothing asks about, and that has two references as
    // its key and nothing else, is in order if the rows are.

    [Rule]
    static Facts<CanBeInOrder> Candidates(Table<FactIn> facts) =>
        from fact in facts.Rows
        where fact.In.Target == Target.Cuda && fact.In.IsMerged
        where fact.Way == FinishingWay.Sorted && fact.IsOfOneRule && fact.GrownAt < 0 && !fact.IsRead && fact.HasTable
        where fact.Fact.Keys == 2 && fact.Fact.Columns.Count == 2
        where fact.Fact.Nesting == 0 && fact.Fact.Limit == 0 && fact.Fact.Combine != Combining.Sum
        select new CanBeInOrder(fact);

    [Rule]
    static Facts<RuleGives> Given(Table<DividedRule> rules, Table<FactIn> facts) =>
        from one in rules.Rows
        where !one.GoesToPlaces
        from output in one.Rule.Root.Second
        join fact in facts.Rows on new { one.In, Fact = output.Declared } equals new { fact.In, Fact = (Ref<Declared>?)fact.Fact }
        where output.Kind == NodeKind.Emit && fact.CanBeInOrder
        from relation in one.Rule.Root.First
        select new RuleGives(fact, relation, output);

    [Rule]
    static Facts<PairsMade> Made(Table<RuleGives> gives, Table<PairsOnce> pairs, Table<Inside> columns, Table<Inside> others) =>
        from one in gives.Rows
        join pair in pairs.Rows on one.Relation equals pair.Relation
        join first in columns.Rows on one.Output equals first.Of
        where first.Role == 0 && first.Place == 0 && first.Part == pair.First
        join second in others.Rows on one.Output equals second.Of
        where second.Role == 0 && second.Place == 1 && second.Part == pair.Second
        select new PairsMade(one.Fact, pair.Join);

    [Rule] static Facts<IsInOrder> InOrder(Table<PairsMade> all) => from one in all select new IsInOrder(one.Fact);

    [Rule] static Facts<IsOrderedJoin> Joins(Table<PairsMade> all) => from one in all select new IsOrderedJoin(one.Fact.In, one.Join);
}

/// <summary>Finds which facts are pairs that come in order.</summary>
[Stage(Reads = [typeof(Node), typeof(Inside), typeof(FactIn), typeof(DividedRule), typeof(Declared), typeof(Partition), typeof(Owner), typeof(RowsOnce), typeof(MovesRows)], Rules = [typeof(PassingPairs), typeof(OrderedPairs)])]
public static class PairOrder;
