using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Row functions that the processor's kernels do not call but compute in place. A call has to be made for each row alone, so a kernel with one cannot do several rows
// at a time. What a function does without going round is as good as an expression: each `if` is a choice between what its two sides would give.

/// <summary>How often a row function chooses between ways to go on. What comes after may be written once for each side.</summary>
[Fact(Combine.Sum)] public readonly partial record struct WaysOn(Ref<Owner> Function, int Count);

/// <summary>That a row function does something that only one row at a time can, or too much.</summary>
[Fact(Combine.Any)] public readonly partial record struct StaysCalled(Ref<Owner> Function);

/// <summary>That kernels for a target compute a row function in place.</summary>
[Fact(Combine.Any)] public readonly partial record struct ComputedInPlace(Ref<Owner> Function, Target On);

[Stage(Reads = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Owner), typeof(Together), typeof(ForTarget)], Rules = [typeof(FindingCalled)])]
public static class Dissolving
{
    /// <summary>
    /// How much a function may do. Eight rows at a time do both sides of each choice, and a row alone only one. Up to about this much that is less than what a wrong guess at a
    /// branch costs.
    /// </summary>
    const int MostNodes = 64, MostWays = 6;

    static bool Fits(Ref<Typed> type) => type.Form is TypeForm.Ref || (type.Form is TypeForm.Primitive or TypeForm.Named && type.Fields.Count == 0 && Placing.FitsVector(type.Primitive));

    static bool HasForm(Ref<Typed> type) => type.Form == TypeForm.Optional ? type.Of is { } of && Fits(of) : Fits(type);

    /// <summary>Whether several rows at a time can do what a part of a function does, whatever its parts are.</summary>
    static bool HasForm(Ref<Node> node) => node.Kind switch
    {
        NodeKind.Unary => (UnaryKind)node.Operator is UnaryKind.Not or UnaryKind.Negate or UnaryKind.Complement,
        NodeKind.Binary => Placing.HasVector((BinaryKind)node.Operator) && (!Placing.IsShift((BinaryKind)node.Operator) || (node.Second is { } far && far.Kind == NodeKind.Const)),
        NodeKind.Const or NodeKind.Local or NodeKind.Convert or NodeKind.Choose or NodeKind.Call or NodeKind.None or NodeKind.Some or NodeKind.HasValue or NodeKind.ValueOf
            or NodeKind.Assign or NodeKind.If or NodeKind.Return or NodeKind.Function => true,
        _ => false,
    };

    [Rule] static Facts<WaysOn> Ways(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.If select new WaysOn(node.Owner, 1);

    [Rule]
    static Facts<StaysCalled> ByWhatItDoes(Table<Node> nodes) =>
        from node in nodes.Rows where node.Owner.Kind == OwnerKind.Function && (!HasForm(node) || (node.Type is { } type && !HasForm(type))) select new StaysCalled(node.Owner);

    [Rule] static Facts<StaysCalled> BySize(Table<Owner> owners) => from one in owners.Rows where one.Kind == OwnerKind.Function && one.Nodes.Count > MostNodes select new StaysCalled(one);

    [Rule]
    static Facts<ComputedInPlace> OnProcessors(Table<Owner> owners, Table<ForTarget> targets) =>
        from one in owners.Rows
        where one.Kind == OwnerKind.Function && !one.StaysCalled && one.WaysOn <= MostWays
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
