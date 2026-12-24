using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Expressions of the plan become quantities here. An expression means nothing by itself: what its variables are and where its tables are is
// said by its setting. The same expression in two of them is one quantity all the same, if they say the same of what it uses.

/// <summary>Where expressions are evaluated.</summary>
/// <param name="Order">What was said before it was made has a lower one, as for <see cref="Recorded"/>.</param>
[Table] public readonly partial record struct Setting(Ref<Body> Body, int Order);

/// <summary>What a node stands for in a setting: a variable, or something that is known already.</summary>
[Table] public readonly partial record struct Standing(Ref<Setting> In, Ref<Node> Node, Ref<Recorded> Is);

/// <summary>That a variable is a name for an expression.</summary>
[Table] public readonly partial record struct Definition(Ref<Setting> In, Ref<Node> Variable, Ref<Node> Is);

/// <summary>That a variable is a row that certainly exists, because the kernel goes over the rows of its table.</summary>
[Table] public readonly partial record struct OwnRow(Ref<Setting> In, Ref<Node> Variable);

/// <summary>Where a table is at some time.</summary>
/// <param name="Fact">Where its fact of a row is, if it has one for each.</param>
/// <param name="Members">For a set: where it says which members a row has.</param>
/// <param name="Nesting">Where it says how deep a row is nested.</param>
/// <param name="Grown">For a set that still grows: its number, and otherwise -1.</param>
/// <param name="Owners">Then whose set each member is in, and of which type that is.</param>
/// <param name="Finding">What finds a member.</param>
[Table] public readonly partial record struct Placement(
    Ref<Declared> Table, Ref<FactPlace>? Fact, Ref<Kept>? Members, Ref<Kept>? Nesting, int Grown, Ref<Kept>? Owners, Ref<Typed>? OwnedBy, Ref<Kept>? Finding);

/// <param name="Kept">Null if it is the number of the row.</param>
/// <param name="IsWord">Whether what is kept is the word that orders the value.</param>
[Table] public readonly partial record struct PlacedColumn(Ref<Placement> In, Ref<Name> Name, Ref<Kept>? Kept, bool IsWord);

/// <summary>That tables are there in a setting.</summary>
[Table] public readonly partial record struct Sees(Ref<Setting> In, Ref<Placement> At);

/// <summary>The body that a call of a function goes to, or that says whether a set has a member.</summary>
[Table] public readonly partial record struct Callee(Ref<Setting> In, Ref<Node> Call, int Number);

/// <summary>The growing set in which something is looked for.</summary>
[Table] public readonly partial record struct LooksIn(Ref<Setting> In, Ref<Node> Node, Ref<Placement> At);

/// <summary>What a value of a type is made of.</summary>
/// <param name="Shape">Null if it has one leaf.</param>
/// <param name="Kind">The kind of the first.</param>
/// <param name="Words">How many words order it, and what they are together.</param>
[Table] public readonly partial record struct TypeShape(Ref<Typed> Type, Ref<Shape>? Shape, int Size, Primitive Kind, int Words, Ref<Shape>? WordShape, Primitive WordKind);

/// <summary>Which leaf a field of a struct begins with.</summary>
[Table] public readonly partial record struct FieldPlace(Ref<Typed> Struct, Ref<Name> Field, int First);

[Fact(Combine.Only)] public readonly partial record struct LaidOut(Ref<Typed> Type, Ref<TypeShape> As);

/// <summary>Which leaf of a struct a node that takes a field of one begins with.</summary>
[Fact(Combine.Only)] public readonly partial record struct FieldFrom(Ref<Node> Node, int First);

/// <summary>How many parts a node has that can have any number.</summary>
[Fact(Combine.Max)] public readonly partial record struct PartCount(Ref<Node> Node, int Count);

/// <summary>What a setting gives a meaning.</summary>
[Fact(Combine.Union)] public readonly partial record struct IsGivenIn(Ref<Setting> In, Ref<Node> Node);

[Fact(Combine.Union)] public readonly partial record struct IsOwnIn(Ref<Setting> In, Ref<Node> Variable);

[Fact(Combine.Only)] public readonly partial record struct SeenAt(Ref<Setting> In, Ref<Declared> Table, Ref<Placement> At);

/// <summary>That the value of a node is asked for in a setting, which does not say it.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeededIn(Ref<Setting> In, Ref<Node> Node);

/// <summary>What is said when a setting is there: who needs what.</summary>
[Stage(
    Reads = [
        typeof(Slot), typeof(Body), typeof(Block), typeof(Effect), typeof(LeafKind), typeof(Shape), typeof(KeptColumn), typeof(Kept), typeof(FactPlace), typeof(Recorded),
        typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name),
        typeof(Setting), typeof(Standing), typeof(Definition), typeof(OwnRow), typeof(Placement), typeof(PlacedColumn), typeof(Sees), typeof(Callee), typeof(LooksIn), typeof(TypeShape), typeof(FieldPlace)],
    Rules = [typeof(NeedingValues)])]
public static class Questions
{
    [Rule] static Facts<LaidOut> Shapes(Table<TypeShape> all) => from one in all.Rows select new LaidOut(one.Type, one);

    [Rule]
    static Facts<FieldFrom> Fields(Table<Node> nodes, Table<FieldPlace> fields) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.FieldOf
        from value in node.First from type in value.Type from name in node.Name
        join field in fields.Rows on new { Struct = type, Field = name } equals new { field.Struct, field.Field }
        select new FieldFrom(node, field.First);

    [Rule] static Facts<PartCount> Parts(Table<Inside> all) => from one in all.Rows where one.Of.Kind is NodeKind.Call or NodeKind.Make select new PartCount(one.Of, one.Place + 1);

    [Rule] static Facts<IsGivenIn> Given(Table<Standing> all) => from one in all.Rows select new IsGivenIn(one.In, one.Node);

    [Rule] static Facts<IsOwnIn> Own(Table<OwnRow> all) => from one in all.Rows select new IsOwnIn(one.In, one.Variable);

    [Rule] static Facts<SeenAt> Places(Table<Sees> all) => from one in all.Rows select new SeenAt(one.In, one.At.Table, one.At);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class NeedingValues
{
    [Rule] static Facts<NeededIn> Asked(Table<Recorded> all) => from one in all.Rows from env in one.In from node in one.Node where !env.IsGivenIn.Contains(node) select new NeededIn(env, node);

    [Rule]
    static Facts<NeededIn> Parts(Table<NeededIn> all, Table<Inside> parts) =>
        from one in all join part in parts.Rows on one.Node equals part.Of where !one.In.IsGivenIn.Contains(part.Part) select new NeededIn(one.In, part.Part);

    [Rule]
    static Facts<NeededIn> Definitions(Table<NeededIn> all, Table<Definition> definitions) =>
        from one in all
        join definition in definitions.Rows on new { one.In, Variable = one.Node } equals new { definition.In, definition.Variable }
        where !one.In.IsGivenIn.Contains(definition.Is)
        select new NeededIn(one.In, definition.Is);
}
