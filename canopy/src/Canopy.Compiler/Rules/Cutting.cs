using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Repeats whose rules go from one growing fact to another. Rows are found by a value through an index, which grows as rows are added. A value
// that comes from a growing fact is not there when its row is, so an index by it would miss rows. And where rows are found by joining others,
// new ones come between those that were there, so an index of them would find the wrong ones. In both cases the rows that have been found so
// far become a fact of their own, a helper. It grows like every other one, so each step goes over what is new and nothing twice. These say where
// a rule is cut for that: the innermost place first, one for each rule. The rule is then written anew and asked about again.

/// <summary>That a table grows in a repeat.</summary>
[Table] public readonly partial record struct GrowsHere(Ref<Together> In, Ref<Declared> Table);

/// <summary>That something reads what grows, itself or in its parts.</summary>
[Fact(Combine.Any)] public readonly partial record struct ReadsGrown(Ref<Node> Node);

/// <summary>That rows do not simply come one after another: somewhere they are found by others, or several come from one.</summary>
[Fact(Combine.Any)] public readonly partial record struct FindsSeveral(Ref<Node> Node);

[Fact(Combine.Union)] public readonly partial record struct HasVariable(Ref<Node> Node, Ref<Node> Variable);

/// <summary>What a variable is a name for, or what it is taken out of.</summary>
[Fact(Combine.Only)] public readonly partial record struct NameFor(Ref<Node> Variable, Ref<Node> Value);

/// <summary>That a variable comes from a growing fact, itself or through others.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsLateVariable(Ref<Node> Variable);

/// <summary>The variables that one is made from, itself among them.</summary>
[Fact(Combine.Union)] public readonly partial record struct MadeFrom(Ref<Node> Variable, Ref<Node> From);

/// <summary>That a growing fact is asked for of a row that is made from this variable.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAskedAbout(Ref<Node> Variable);

/// <summary>The variables that rows have. Rows that were only asked about give none.</summary>
[Fact(Combine.Union)] public readonly partial record struct RowsGive(Ref<Node> Rows, Ref<Node> Variable);

/// <summary>That a growing fact is read of a row that itself comes from one.</summary>
[Fact(Combine.Any)] public readonly partial record struct AsksLate(Ref<Node> Node);

/// <summary>That some key of one side of a join comes from a growing fact.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasLateLeftKey(Ref<Node> Join);

[Fact(Combine.Any)] public readonly partial record struct HasLateRightKey(Ref<Node> Join);

/// <summary>That rows of a side of a join do not stay as they are found.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUnsteadyLeft(Ref<Node> Join);

[Fact(Combine.Any)] public readonly partial record struct IsUnsteadyRight(Ref<Node> Join);

/// <summary>That a growing fact is asked for of a row that one side of a join gives. What is new then begins there, and looks for rows of the other side.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAskedThrough(Ref<Node> Side);

/// <summary>The rows below a step of a rule that would have to be a fact of their own for it.</summary>
[Fact(Combine.Only)] public readonly partial record struct CutBelow(Ref<Node> Step, Ref<Node> Rows);

/// <summary>The first step that wants some rows cut off.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstCutting(Ref<Owner> Rule, Ref<Node> Step);

[Fact(Combine.Any)] public readonly partial record struct HasCutting(Ref<Owner> Rule);

/// <summary>Where a rule is cut.</summary>
[Fact(Combine.Only)] public readonly partial record struct RuleCut(Ref<Owner> Rule, Ref<Node> Rows);

[Fact(Combine.Any)] public readonly partial record struct IsUnderCut(Ref<Node> Node);

/// <summary>A name for a set in what is cut off. A set is no value that a row can keep, so the name is given up: what it is taken from says as much.</summary>
[Fact(Combine.Min)] public readonly partial record struct NameGivenUp(Ref<Owner> Rule, Ref<Node> Let);

/// <summary>That something stays in the rule that is cut.</summary>
[Fact(Combine.Any)] public readonly partial record struct StaysInRule(Ref<Node> Node);

/// <summary>A variable of the rows that are cut off which the rule still needs, so that the helper keeps it.</summary>
[Fact(Combine.Any)] public readonly partial record struct KeptAcross(Ref<Owner> Rule, Ref<Node> Variable);

[Repeat(BoundedBy = "how deep rules are nested")]
static class LookingBelow
{
    [Rule]
    static Facts<ReadsGrown> Read(Table<Node> nodes, Table<GrowsHere> grown) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.FactOf || node.Kind == NodeKind.Scan
        from table in node.Declared
        join one in grown.Rows on new { node.Owner.In, Table = table } equals new { one.In, one.Table }
        select new ReadsGrown(node);

    [Rule] static Facts<ReadsGrown> Above(Table<Inside> parts) => from part in parts.Rows where part.Part.ReadsGrown select new ReadsGrown(part.Of);

    [Rule] static Facts<FindsSeveral> Found(Table<Node> nodes) => from node in nodes.Rows where node.Kind is NodeKind.Join or NodeKind.Expand or NodeKind.Members select new FindsSeveral(node);

    [Rule] static Facts<FindsSeveral> Over(Table<Inside> parts) => from part in parts.Rows where part.Part.FindsSeveral select new FindsSeveral(part.Of);

    [Rule] static Facts<HasVariable> Itself(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Local && node.Owner.In.IsRepeat select new HasVariable(node, node);

    [Rule] static Facts<HasVariable> ByParts(Table<Inside> parts) => from part in parts.Rows from variable in part.Part.HasVariable select new HasVariable(part.Of, variable);
}

[Repeat(BoundedBy = "how long variables follow each other")]
static class FollowingNames
{
    [Rule] static Facts<NameFor> Lets(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let from variable in node.Second from value in node.Third select new NameFor(variable, value);

    [Rule] static Facts<NameFor> Taken(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Present from variable in node.Third from value in node.Second select new NameFor(variable, value);

    [Rule] static Facts<IsLateVariable> Read(Table<NameFor> names) => from one in names where one.Value.ReadsGrown select new IsLateVariable(one.Variable);

    [Rule]
    static Facts<IsLateVariable> Through(Table<NameFor> names) =>
        from one in names from variable in one.Value.HasVariable where variable != one.Variable && variable.IsLateVariable select new IsLateVariable(one.Variable);

    [Rule] static Facts<MadeFrom> Itself(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Local && node.Owner.In.IsRepeat select new MadeFrom(node, node);

    [Rule]
    static Facts<MadeFrom> Further(Table<NameFor> names) =>
        from one in names from variable in one.Value.HasVariable where variable != one.Variable from from_ in variable.MadeFrom select new MadeFrom(one.Variable, from_);
}

static class Judging
{
    [Rule]
    static Facts<IsAskedAbout> Asked(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.FactOf && node.ReadsGrown
        from row in node.First
        from variable in row.HasVariable
        from from_ in variable.MadeFrom
        select new IsAskedAbout(from_);
}

[Repeat(BoundedBy = "how deep rules are nested")]
static class WeighingRows
{
    [Rule]
    static Facts<RowsGive> Passed(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind is NodeKind.Exists or NodeKind.Fewer or NodeKind.Filter or NodeKind.Let or NodeKind.Present or NodeKind.Expand or NodeKind.Members or NodeKind.Join
        from input in node.First
        from variable in input.RowsGive
        select new RowsGive(node, variable);

    [Rule]
    static Facts<RowsGive> Joined(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Join from side in node.Second from variable in side.RowsGive select new RowsGive(node, variable);

    [Rule] static Facts<RowsGive> Named(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let from variable in node.Second select new RowsGive(node, variable);

    [Rule]
    static Facts<RowsGive> Added(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind is NodeKind.Present or NodeKind.Expand or NodeKind.Members from variable in node.Third select new RowsGive(node, variable);

    [Rule]
    static Facts<RowsGive> Others(Table<Node> nodes) =>
        from node in nodes.Rows
        where Shaping.IsRelation(node.Kind) && !(node.Kind is NodeKind.Exists or NodeKind.Fewer or NodeKind.Filter or NodeKind.Let or NodeKind.Present or NodeKind.Expand or NodeKind.Members or NodeKind.Join)
        from variable in node.HasVariable
        select new RowsGive(node, variable);

    [Rule]
    static Facts<AsksLate> Read(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.FactOf && node.ReadsGrown
        from row in node.First
        from variable in row.HasVariable
        where variable.IsLateVariable
        select new AsksLate(node);

    [Rule] static Facts<AsksLate> Above(Table<Inside> parts) => from part in parts.Rows where part.Part.AsksLate select new AsksLate(part.Of);
}

static class Sides
{
    [Rule]
    static Facts<HasLateLeftKey> LeftKeys(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.Join && part.Role == 2 from variable in part.Part.HasVariable where variable.IsLateVariable select new HasLateLeftKey(part.Of);

    [Rule]
    static Facts<HasLateRightKey> RightKeys(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.Join && part.Role == 3 from variable in part.Part.HasVariable where variable.IsLateVariable select new HasLateRightKey(part.Of);

    [Rule]
    static Facts<IsUnsteadyLeft> Left(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Join
        from side in node.First
        where node.HasLateLeftKey || (side.ReadsGrown && side.FindsSeveral)
        select new IsUnsteadyLeft(node);

    [Rule]
    static Facts<IsUnsteadyRight> Right(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Join
        from side in node.Second
        where node.HasLateRightKey || (side.ReadsGrown && side.FindsSeveral)
        select new IsUnsteadyRight(node);

    [Rule]
    static Facts<IsAskedThrough> Asked(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Join
        from side in node.Second
        from variable in side.RowsGive
        where variable.IsAskedAbout
        select new IsAskedThrough(side);
}

/// <summary>Finds the steps that want rows cut off, and the first of them in each rule.</summary>
static class ChoosingCut
{
    [Rule]
    static Facts<CutBelow> OfRight(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Join && node.IsUnsteadyRight from side in node.Second select new CutBelow(node, side);

    [Rule]
    static Facts<CutBelow> OfLeft(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Join && !node.IsUnsteadyRight && node.IsUnsteadyLeft
        from left in node.First
        from right in node.Second
        where right.ReadsGrown || right.IsAskedThrough
        select new CutBelow(node, left);

    [Rule]
    static Facts<CutBelow> Asking(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind is NodeKind.Filter or NodeKind.Present or NodeKind.Expand or NodeKind.Members
        from input in node.First
        from part in node.Second
        where part.AsksLate
        select new CutBelow(node, input);

    [Rule]
    static Facts<CutBelow> Named(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Let from input in node.First from value in node.Third where value.AsksLate select new CutBelow(node, input);

    [Rule] static Facts<FirstCutting> First(Table<CutBelow> all) => from one in all select new FirstCutting(one.Step.Owner, one.Step);

    [Rule] static Facts<HasCutting> Any(Table<CutBelow> all) => from one in all select new HasCutting(one.Step.Owner);

    [Rule] static Facts<RuleCut> AtStep(Table<FirstCutting> all, Table<CutBelow> below) => from one in all join cut in below.Rows on one.Step equals cut.Step select new RuleCut(one.Rule, cut.Rows);

    /// <summary>If no step wants it, a rule that asks late for what it makes is cut before it makes it.</summary>
    [Rule]
    static Facts<RuleCut> AtEnd(Table<Owner> owners) =>
        from owner in owners.Rows
        where owner.Kind == OwnerKind.Rule && owner.In.IsRepeat && !owner.HasCutting
        from output in owner.Root.Second
        where output.AsksLate
        from rows in owner.Root.First
        select new RuleCut(owner, rows);
}

[Repeat(BoundedBy = "how deep rules are nested")]
static class SplittingRule
{
    [Rule] static Facts<IsUnderCut> Top(Table<RuleCut> cuts) => from cut in cuts select new IsUnderCut(cut.Rows);

    [Rule] static Facts<IsUnderCut> Below(Table<Inside> parts) => from part in parts.Rows where part.Of.IsUnderCut select new IsUnderCut(part.Part);

    [Rule] static Facts<StaysInRule> Root(Table<RuleCut> cuts) => from cut in cuts select new StaysInRule(cut.Rule.Root);

    [Rule]
    static Facts<StaysInRule> Beside(Table<Inside> parts, Table<RuleCut> cuts) =>
        from part in parts.Rows
        where part.Of.StaysInRule
        join cut in cuts.Rows on part.Of.Owner equals cut.Rule
        where part.Part != cut.Rows
        select new StaysInRule(part.Part);
}

static class Splits
{
    [Rule]
    static Facts<NameGivenUp> Sets(Table<Node> nodes) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.Let && node.IsUnderCut
        from variable in node.Second
        from type in variable.Type
        where type.Form == TypeForm.Set
        select new NameGivenUp(node.Owner, node);

    [Rule]
    static Facts<KeptAcross> Kept(Table<RuleCut> cuts) =>
        from cut in cuts from variable in cut.Rows.RowsGive where variable.StaysInRule select new KeptAcross(cut.Rule, variable);
}

[Stage(
    Reads = [typeof(GrowsHere), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Declared)],
    Rules = [
        typeof(LookingBelow), typeof(FollowingNames), typeof(Judging), typeof(WeighingRows), typeof(Sides), typeof(ChoosingCut), typeof(SplittingRule), typeof(Splits)])]
public static class RuleCutting;
