using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Row functions that the processor's kernels do not call but compute in place. A call has to be made for each row alone, so a kernel with one cannot do several rows
// at a time. What a function does without going round is as good as an expression: each `if` is a choice between what its two sides would give.

/// <summary>How often a row function chooses between ways to go on. What comes after may be written once for each side.</summary>
[Fact(Combine.Sum)] public readonly partial record struct WaysOn(Ref<Owner> Function, int Count);

/// <summary>How often the loops of a row function go round, one after another.</summary>
[Fact(Combine.Sum)] public readonly partial record struct RoundsIn(Ref<Owner> Function, long Count);

/// <summary>That a side of a choice goes round: 1 for what is done if it holds, 2 for the other.</summary>
[Fact(Combine.Any)] public readonly partial record struct GoesRoundOn(Ref<Node> Choice, int Side);

/// <summary>How many choices of a row function go round on both sides, so that no row gets by without.</summary>
[Fact(Combine.Sum)] public readonly partial record struct EvenWays(Ref<Owner> Function, int Count);

/// <summary>That a row function goes round outside of its choices, which rows that return in one of them do not.</summary>
[Fact(Combine.Any)] public readonly partial record struct GoesRoundOutside(Ref<Owner> Function);

/// <summary>That a variable counts the rounds of a loop, so that it is a constant in each.</summary>
[Fact(Combine.Any)] public readonly partial record struct CountsRounds(Ref<Node> Variable);

/// <summary>That a struct has a field that several rows at a time cannot have.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasWideField(Ref<Typed> Struct);

/// <summary>That a row function does something that only one row at a time can, or too much.</summary>
[Fact(Combine.Any)] public readonly partial record struct StaysCalled(Ref<Owner> Function);

/// <summary>That kernels for a target compute a row function in place.</summary>
[Fact(Combine.Any)] public readonly partial record struct ComputedInPlace(Ref<Owner> Function, Target On);

[Stage(Reads = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(ForTarget)], Rules = [typeof(FindingCalled)])]
public static class Dissolving
{
    /// <summary>
    /// How much a function may do. Eight rows at a time do both sides of each choice, and a row alone only one. Up to about this much that is less than what a wrong guess at a
    /// branch costs.
    /// </summary>
    const int MostNodes = 64, MostWays = 6, MostFields = 8;

    /// <summary>The same for a function whose loops go round for every row, whatever it is. Each round is written out, so it is the code that must not grow too much.</summary>
    const int MostRounds = 64, MostInRounds = 2400;

    static bool Fits(Ref<Typed> type) => type.Form is TypeForm.Ref || (type.Form is TypeForm.Primitive or TypeForm.Named && type.Fields.Count == 0 && Placing.FitsVector(type.Primitive));

    static bool HasForm(Ref<Typed> type) =>
        type.Form == TypeForm.Optional ? type.Of is { } of && Fits(of) : type.Form == TypeForm.Named && type.Fields.Count > 0 ? type.Fields.Count <= MostFields && !type.HasWideField : Fits(type);

    // A struct in a struct counts as wide.
    [Rule] static Facts<HasWideField> Fields(Table<Typed> types) => from type in types.Rows from field in type.Fields.Rows where !Fits(field.Type) select new HasWideField(type);

    /// <summary>Whether several rows at a time can do what a part of a function does, whatever its parts are.</summary>
    static bool HasForm(Ref<Node> node) => node.Kind switch
    {
        NodeKind.Unary => (UnaryKind)node.Operator is UnaryKind.Not or UnaryKind.Negate or UnaryKind.Complement,
        NodeKind.Binary => Placing.HasVector((BinaryKind)node.Operator) && (!Placing.IsShift((BinaryKind)node.Operator) || (node.Second is { } far && (far.Kind == NodeKind.Const || far.CountsRounds))),
        NodeKind.Const or NodeKind.Local or NodeKind.Convert or NodeKind.Choose or NodeKind.Call or NodeKind.None or NodeKind.Some or NodeKind.HasValue or NodeKind.ValueOf or NodeKind.Make or NodeKind.FieldOf
            or NodeKind.Assign or NodeKind.If or NodeKind.Loop or NodeKind.Return or NodeKind.Function => true,
        _ => false,
    };

    [Rule] static Facts<WaysOn> Ways(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.If select new WaysOn(node.Owner, 1);

    [Rule]
    static Facts<StaysCalled> ByWhatItDoes(Table<Node> nodes) =>
        from node in nodes.Rows where node.Owner.Kind == OwnerKind.Function && (!HasForm(node) || (node.Type is { } type && !HasForm(type))) select new StaysCalled(node.Owner);

    [Rule] static Facts<RoundsIn> Rounds(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Loop select new RoundsIn(node.Owner, node.Operator);

    [Rule] static Facts<CountsRounds> Counters(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Loop from variable in node.First select new CountsRounds(variable);

    [Rule]
    static Facts<GoesRoundOn> Sides(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.If && part.Part.Kind == NodeKind.Loop && part.Of.Owner.Kind == OwnerKind.Function select new GoesRoundOn(part.Of, part.Role);

    [Rule]
    static Facts<EvenWays> Even(Table<GoesRoundOn> sides, Table<GoesRoundOn> others) =>
        from one in sides where one.Side == 1 join other in others on new { one.Choice, Side = 2 } equals new { other.Choice, other.Side } select new EvenWays(one.Choice.Owner, 1);

    [Rule] static Facts<GoesRoundOutside> Outside(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.Function && part.Part.Kind == NodeKind.Loop select new GoesRoundOutside(part.Of.Owner);

    // A row alone goes round only where it has to, and several rows would if one of them had to. So every row has to, whichever way it goes.
    static bool IsTooMuch(int nodes, int ways, long rounds, int even, bool isOutside) =>
        ways > MostWays || (rounds == 0 ? nodes > MostNodes : ways != even || (ways > 0 && isOutside) || rounds > MostRounds || nodes * rounds > MostInRounds);

    [Rule] static Facts<StaysCalled> BySize(Table<Owner> owners) => from one in owners.Rows where one.Kind == OwnerKind.Function && IsTooMuch(one.Nodes.Count, one.WaysOn, one.RoundsIn, one.EvenWays, one.GoesRoundOutside) select new StaysCalled(one);

    [Rule]
    static Facts<StaysCalled> ByLoopsInLoops(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.Loop && part.Part.Kind == NodeKind.Loop && part.Of.Owner.Kind == OwnerKind.Function select new StaysCalled(part.Of.Owner);

    [Rule]
    static Facts<ComputedInPlace> OnProcessors(Table<Owner> owners, Table<ForTarget> targets) =>
        from one in owners.Rows
        where one.Kind == OwnerKind.Function && !one.StaysCalled
        join target in targets.Rows on Target.Cpu equals target.Of
        select new ComputedInPlace(one, target.Of);
}

[Repeat(BoundedBy = "how deep functions call each other")]
static class FindingCalled
{
    // What calls a function that stays one has a call.
    [Rule]
    static Facts<StaysCalled> ByWhatItCalls(Table<StaysCalled> called, Table<Node> nodes) =>
        from one in called
        join node in nodes.Rows on new { Kind = NodeKind.Call, one.Function.Name } equals new { node.Kind, node.Name }
        where node.Owner.Kind == OwnerKind.Function
        select new StaysCalled(node.Owner);
}
