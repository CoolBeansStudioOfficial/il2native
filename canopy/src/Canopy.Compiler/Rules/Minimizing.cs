using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Steps over a finite state are made as small as they can be (section 3.2). First the rules say what of an expression is asked of the state,
// and what of the row is asked with it. Then WorkingOut computes each of these for every state and every answer about the row. Last the states
// that cannot be reached go, and those that nothing tells apart become one (Moore 1956).

/// <summary>An expression over states: what a step makes of them, or something else that is computed with them.</summary>
/// <param name="IsStep">Whether what it gives is a state.</param>
[Table] public readonly partial record struct Asker(Ref<Owner> Of, bool IsStep);

/// <summary>A variable that holds a state in an expression.</summary>
[Table] public readonly partial record struct HeldState(Ref<Node> Variable);

/// <summary>That a type has values that cannot all be tried.</summary>
[Fact(Combine.Any)] public readonly partial record struct NotFinite(Ref<Typed> Type);

[Fact(Combine.Any)] public readonly partial record struct DependsOnState(Ref<Node> Node);

/// <summary>That a node reads something of a row, so that it is no constant.</summary>
[Fact(Combine.Any)] public readonly partial record struct ReadsRow(Ref<Node> Node);

/// <summary>An expression that is computed for every state: all of a step, or the largest part of something else that has few values.</summary>
[Fact(Combine.Any)] public readonly partial record struct ComputedRoot(Ref<Node> Node);

[Fact(Combine.Any)] public readonly partial record struct UnderRoot(Ref<Node> Root, Ref<Node> Node);

/// <summary>Something that a computed expression asks of its row, or a state that it reads: what all its values are tried for.</summary>
[Fact(Combine.Any)] public readonly partial record struct AskedOf(Ref<Node> Root, Ref<Node> Node);

[Repeat(BoundedBy = "how deep structs are inside each other")]
static class FindingFinite
{
    [Rule]
    static Facts<NotFinite> Simple(Table<Typed> types) =>
        from type in types.Rows where type.Form != TypeForm.Named && !(type.Form == TypeForm.Primitive && type.Primitive == Primitive.Bool) select new NotFinite(type);

    [Rule] static Facts<NotFinite> Structs(Table<Typed> types) => from type in types.Rows where type.Form == TypeForm.Named from field in type.Fields.Rows where field.Type.NotFinite select new NotFinite(type);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class FindingDependence
{
    [Rule] static Facts<DependsOnState> Variables(Table<HeldState> all) => from one in all select new DependsOnState(one.Variable);

    [Rule] static Facts<DependsOnState> Parts(Table<Inside> parts) => from part in parts.Rows where part.Part.DependsOnState select new DependsOnState(part.Of);

    [Rule]
    static Facts<ReadsRow> Leaves(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind is NodeKind.Local or NodeKind.ColumnOf or NodeKind.FactOf or NodeKind.NestingOf select new ReadsRow(node);

    [Rule] static Facts<ReadsRow> Further(Table<Inside> parts) => from part in parts.Rows where part.Part.ReadsRow select new ReadsRow(part.Of);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class FindingAsked
{
    static bool IsValue(Ref<Node> node) => node.Type is { } type && !type.NotFinite;

    [Rule] static Facts<ComputedRoot> Steps(Table<Asker> all) => from one in all where one.IsStep select new ComputedRoot(one.Of.Root);

    [Rule]
    static Facts<ComputedRoot> Whole(Table<Asker> all) =>
        from one in all where !one.IsStep && one.Of.Root.DependsOnState && IsValue(one.Of.Root) select new ComputedRoot(one.Of.Root);

    // The largest parts that have few values, of what has many.
    [Rule]
    static Facts<ComputedRoot> Parts(Table<Inside> parts) =>
        from part in parts.Rows where part.Part.DependsOnState && IsValue(part.Part) && !IsValue(part.Of) select new ComputedRoot(part.Part);

    [Rule] static Facts<UnderRoot> Roots(Table<ComputedRoot> all) => from one in all select new UnderRoot(one.Node, one.Node);

    [Rule]
    static Facts<UnderRoot> Below(Table<UnderRoot> all, Table<Inside> parts) =>
        from one in all where one.Node.DependsOnState join part in parts.Rows on one.Node equals part.Of select new UnderRoot(one.Root, part.Part);

    [Rule] static Facts<AskedOf> States(Table<UnderRoot> all, Table<HeldState> held) => from one in all join state in held on one.Node equals state.Variable select new AskedOf(one.Root, one.Node);

    // A part that the state has no say in is asked of the row as a whole, if it has few values. What has many cannot be tried, and then the
    // states are told apart.
    [Rule]
    static Facts<AskedOf> OfRow(Table<UnderRoot> all) =>
        from one in all where !one.Node.DependsOnState && one.Node.ReadsRow && IsValue(one.Node) select new AskedOf(one.Root, one.Node);
}

[Stage(
    Reads = [typeof(Typed), typeof(Field), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(Asker), typeof(HeldState), typeof(Name), typeof(Declared)],
    Rules = [typeof(FindingFinite), typeof(FindingDependence)])]
public static class FindingStateUses;

[Stage(
    Reads = [typeof(Node), typeof(Inside), typeof(Asker), typeof(HeldState), typeof(Owner), typeof(Together), typeof(NotFinite), typeof(DependsOnState), typeof(ReadsRow), typeof(Typed), typeof(Field)],
    Rules = [typeof(FindingAsked)])]
public static class StateQuestions;

/// <summary>Finds what expressions over states ask for.</summary>
[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(Asker), typeof(HeldState), typeof(byte)],
    Stages = [typeof(FindingStateUses), typeof(StateQuestions)],
    Outputs = [typeof(ComputedRoot), typeof(AskedOf)])]
public static partial class StateAsking;

// The states of all steps are rows of one table, and each answer that a row can give to something that is asked has a number of its own.

/// <summary>A value that a state can have.</summary>
[Table] public readonly partial record struct OneState(int Number);

/// <summary>Two states of one step.</summary>
[Table] public readonly partial record struct StatePair(Ref<OneState> A, Ref<OneState> B);

/// <summary>A state that rows can begin with.</summary>
[Table] public readonly partial record struct BeginsAs(Ref<OneState> At);

/// <summary>What a step leads to from a state, for one answer of the row.</summary>
[Table] public readonly partial record struct StateMove(Ref<OneState> From, int Letter, Ref<OneState> To);

/// <summary>What a step leads to from two states that it takes together.</summary>
[Table] public readonly partial record struct TakenTogether(Ref<OneState> A, Ref<OneState> B, int Letter, Ref<OneState> To);

/// <summary>What something else gives for a state.</summary>
[Table] public readonly partial record struct ShownBy(Ref<OneState> At, int Letter, int Value);

[Fact(Combine.Any)] public readonly partial record struct StateReached(Ref<OneState> At);

[Fact(Combine.Any)] public readonly partial record struct ToldApart(Ref<StatePair> Pair);

/// <summary>The first state that can be reached and that nothing tells apart from this one.</summary>
[Fact(Combine.Min)] public readonly partial record struct SameState(Ref<OneState> At, int Number);

[Repeat(BoundedBy = "the number of states")]
static class ReachingStates
{
    [Rule] static Facts<StateReached> Begins(Table<BeginsAs> all) => from one in all select new StateReached(one.At);

    [Rule] static Facts<StateReached> Moves(Table<StateMove> all) => from one in all where one.From.StateReached select new StateReached(one.To);

    [Rule] static Facts<StateReached> Joins(Table<TakenTogether> all) => from one in all where one.A.StateReached && one.B.StateReached select new StateReached(one.To);
}

/// <summary>Which pairs of states something tells apart.</summary>
[Repeat(BoundedBy = "the number of pairs of states")]
static class TellingApart
{
    [Rule]
    static Facts<ToldApart> ByWhatIsShown(Table<StatePair> pairs, Table<ShownBy> shown, Table<ShownBy> others) =>
        from pair in pairs.Rows
        where pair.A.StateReached && pair.B.StateReached
        join one in shown on pair.A equals one.At
        join other in others on new { At = pair.B, one.Letter } equals new { other.At, other.Letter }
        where one.Value != other.Value
        select new ToldApart(pair);

    [Rule]
    static Facts<ToldApart> ByMoves(Table<ToldApart> all, Table<StateMove> moves, Table<StateMove> others, Table<StatePair> pairs) =>
        from apart in all
        join one in moves on apart.Pair.A equals one.To
        join other in others on new { To = apart.Pair.B, one.Letter } equals new { other.To, other.Letter }
        where one.From.StateReached && other.From.StateReached
        join pair in pairs.Rows on new { A = one.From, B = other.From } equals new { pair.A, pair.B }
        select new ToldApart(pair);

    [Rule]
    static Facts<ToldApart> ByFirst(Table<ToldApart> all, Table<TakenTogether> joins, Table<TakenTogether> others, Table<StatePair> pairs) =>
        from apart in all
        join one in joins on apart.Pair.A equals one.To
        join other in others on new { To = apart.Pair.B, one.B, one.Letter } equals new { other.To, other.B, other.Letter }
        where one.A.StateReached && other.A.StateReached && one.B.StateReached
        join pair in pairs.Rows on new { A = one.A, B = other.A } equals new { pair.A, pair.B }
        select new ToldApart(pair);

    [Rule]
    static Facts<ToldApart> BySecond(Table<ToldApart> all, Table<TakenTogether> joins, Table<TakenTogether> others, Table<StatePair> pairs) =>
        from apart in all
        join one in joins on apart.Pair.A equals one.To
        join other in others on new { To = apart.Pair.B, one.A, one.Letter } equals new { other.To, other.A, other.Letter }
        where one.B.StateReached && other.B.StateReached && one.A.StateReached
        join pair in pairs.Rows on new { A = one.B, B = other.B } equals new { pair.A, pair.B }
        select new ToldApart(pair);
}

[Stage(
    Reads = [typeof(StatePair), typeof(OneState), typeof(BeginsAs), typeof(StateMove), typeof(TakenTogether), typeof(ShownBy)],
    Rules = [typeof(ReachingStates), typeof(TellingApart)])]
public static class TellingStates;

[Stage(Reads = [typeof(StatePair), typeof(OneState), typeof(ToldApart), typeof(StateReached)])]
public static class FirstAlike
{
    [Rule]
    static Facts<SameState> First(Table<StatePair> pairs) =>
        from pair in pairs.Rows where pair.A.StateReached && pair.B.StateReached && !pair.ToldApart select new SameState(pair.A, pair.B.Number);
}

/// <summary>Finds which states can be one.</summary>
[Pipeline(
    Inputs = [typeof(OneState), typeof(StatePair), typeof(BeginsAs), typeof(StateMove), typeof(TakenTogether), typeof(ShownBy)],
    Stages = [typeof(TellingStates), typeof(FirstAlike)],
    Outputs = [typeof(SameState)])]
public static partial class StateUniting;
