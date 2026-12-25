using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Parallel;

namespace Canopy.Compiler.Rules;

// A join of two tables goes over the rows of the first in their order, and finds those of the second by buckets. If each bucket has its rows in
// order, which the card sees to where it is asked, the pairs come in the order of the first row and then of the second, each once. A fact of
// such pairs is in order already, so that nothing has to be sorted, divided or taken.

/// <summary>That the table of a fact is what one rule makes, which is such pairs.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsInOrder(Ref<FactIn> Fact);

/// <summary>A join whose second side has to have the rows of each bucket in order.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOrderedJoin(Ref<Partition> In, Ref<Node> Join);

/// <summary>A target whose buckets can be put in the order of their rows, so that the pairs of a join come in order.</summary>
[Table] public readonly partial record struct OrdersPairs(Target Target);

/// <summary>A relation that gives what comes out of a join: the join itself, or a step behind it.</summary>
[Fact(Combine.Any)] public readonly partial record struct BehindJoin(Ref<Node> Relation, Ref<Node> Join);

[Repeat(BoundedBy = "how deep rules are")]
static class PassingJoins
{
    [Rule] static Facts<BehindJoin> Joined(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Join select new BehindJoin(node, node);

    [Rule]
    static Facts<BehindJoin> Passed(Table<Node> nodes, Table<BehindJoin> known) =>
        from node in nodes.Rows where OnceSteps.IsStep(node.Kind) from input in node.First join one in known on input equals one.Relation select new BehindJoin(node, one.Join);
}

/// <summary>A fact of pairs, and the join that makes them.</summary>
[Fact(Combine.Any)] public readonly partial record struct PairsMade(Ref<FactIn> Fact, Ref<Node> Join);

/// <summary>That the table of a fact would be in order if one rule made pairs of rows for it in order.</summary>
[Fact(Combine.Any)] public readonly partial record struct CanBeInOrder(Ref<FactIn> Fact);

[Fact(Combine.Any)] public readonly partial record struct RuleGives(Ref<FactIn> Fact, Ref<Node> Relation, Ref<Node> Output);

public static class OrderedPairs
{
    // What one rule makes of a fact that nothing asks about, and that has two references as its key and nothing else, is in order if the rows
    // are.

    [Rule]
    static Facts<CanBeInOrder> Candidates(Table<FactIn> facts, Table<OrdersPairs> targets) =>
        from fact in facts.Rows
        join target in targets.Rows on fact.In.Target equals target.Target
        where fact.In.IsMerged && fact.IsOfPairs
        where fact.Way == FinishingWay.Sorted && !fact.IsRead && fact.HasTable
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
    static Facts<PairsMade> Made(Table<RuleGives> gives, Table<BehindJoin> joins) =>
        from one in gives.Rows join behind in joins.Rows on one.Relation equals behind.Relation select new PairsMade(one.Fact, behind.Join);

    [Rule] static Facts<IsInOrder> InOrder(Table<PairsMade> all) => from one in all select new IsInOrder(one.Fact);

    [Rule] static Facts<IsOrderedJoin> Joins(Table<PairsMade> all) => from one in all select new IsOrderedJoin(one.Fact.In, one.Join);
}

/// <summary>Finds which facts are pairs that come in order.</summary>
[Stage(Reads = [typeof(Node), typeof(FactIn), typeof(DividedRule), typeof(Declared), typeof(Partition), typeof(Owner), typeof(OrdersPairs)], Rules = [typeof(PassingJoins), typeof(OrderedPairs)])]
public static class PairOrder;
