using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Expressions of the plan become quantities here. An expression means nothing by itself: what its variables are and where its tables are is
// said by its setting. The same expression in two of them is one quantity all the same, if they say the same of what it uses.

/// <summary>Where expressions are evaluated.</summary>
/// <param name="Order">What was said before it was made has a lower one, as for <see cref="Recorded"/>. No other setting of the body has the same.</param>
[Fact(Combine.Any)] public readonly partial record struct Setting(Ref<Body> Body, int Order);

/// <summary>That a variable is a name for an expression.</summary>
[Fact(Combine.Only)] public readonly partial record struct Defines(Ref<Setting> In, Ref<Node> Variable, Ref<Node> Is);

/// <summary>That something else says what a node is: a variable, or an expression that is known already.</summary>
[Fact(Combine.Union)] public readonly partial record struct IsGivenIn(Ref<Setting> In, Ref<Node> Node);

/// <summary>That a variable is a row that certainly exists, because the kernel goes over the rows of its table.</summary>
[Fact(Combine.Union)] public readonly partial record struct IsOwnIn(Ref<Setting> In, Ref<Node> Variable);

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

/// <summary>Where a table is in a setting.</summary>
[Fact(Combine.Only)] public readonly partial record struct SeenAt(Ref<Setting> In, Ref<Declared> Table, Ref<Placement> At);

/// <summary>The body that a call of a function goes to, or that says whether a set has a member.</summary>
[Fact(Combine.Only)] public readonly partial record struct CallsTo(Ref<Setting> In, Ref<Node> Call, int Number);

/// <summary>The growing set in which something is looked for.</summary>
[Fact(Combine.Only)] public readonly partial record struct LooksAt(Ref<Setting> In, Ref<Node> Node, Ref<Placement> At);

// The same as C# says it, for as long as it does.

[Table] public readonly partial record struct SaidSetting(Ref<SaidBody> Body, int Order);

[Table] public readonly partial record struct SaidStanding(Ref<SaidSetting> In, Ref<Node> Node, Ref<Recorded> Is);

[Table] public readonly partial record struct SaidDefinition(Ref<SaidSetting> In, Ref<Node> Variable, Ref<Node> Is);

[Table] public readonly partial record struct SaidRow(Ref<SaidSetting> In, Ref<Node> Variable);

[Table] public readonly partial record struct SaidPlacement(Ref<SaidSetting> In, Ref<Placement> At);

[Table] public readonly partial record struct SaidCallee(Ref<SaidSetting> In, Ref<Node> Call, int Number);

[Table] public readonly partial record struct SaidGrowing(Ref<SaidSetting> In, Ref<Node> Node, Ref<Placement> At);

[Fact(Combine.Only)] public readonly partial record struct IsBody(Ref<SaidBody> Said, Ref<Body> Is);

[Fact(Combine.Only)] public readonly partial record struct IsBlock(Ref<SaidBlock> Said, Ref<Block> Is);

[Fact(Combine.Only)] public readonly partial record struct IsEffect(Ref<SaidEffect> Said, Ref<Effect> Is);

[Fact(Combine.Only)] public readonly partial record struct IsSetting(Ref<SaidSetting> Said, Ref<Setting> Is);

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

/// <summary>That the value of a node is asked for in a setting, which does not say it.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeededIn(Ref<Setting> In, Ref<Node> Node);

/// <summary>Finds which bodies, blocks, effects and settings there are, and who needs what.</summary>
[Stage(
    Reads = [
        typeof(Slot), typeof(Digits), typeof(SaidBody), typeof(SaidBlock), typeof(SaidEffect), typeof(LeafKind), typeof(Shape), typeof(KeptColumn), typeof(Kept), typeof(FactPlace), typeof(Recorded),
        typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name),
        typeof(SaidSetting), typeof(SaidStanding), typeof(SaidDefinition), typeof(SaidRow), typeof(Placement), typeof(PlacedColumn), typeof(SaidPlacement), typeof(SaidCallee), typeof(SaidGrowing), typeof(TypeShape), typeof(FieldPlace)],
    Rules = [typeof(Blocking), typeof(NeedingValues)])]
public static class Questions
{
    // A kernel may do several rows at a time where each row does its own: an apply, a stream that changes nothing that is there, and a pass
    // along rows of which rules say that it is plain.
    static bool MayBeVectors(Ref<SaidBody> one) => one.As is BodyKind.Apply or BodyKind.Stream || (one.As == BodyKind.Along && one.IsPlain);

    [Rule]
    static Facts<Body> Bodies(Table<SaidBody> all, Table<Digits> digits) =>
        from one in all.Rows join numbers in digits.Rows on 0 equals numbers.Number select new Body(one.Number, one.Target, one.IsFunction, MayBeVectors(one), KernelMaking.Jumps(one.Target) && !MayBeVectors(one), numbers);

    [Rule] static Facts<IsBody> OfBodies(Table<SaidBody> all, Table<Body> bodies) => from one in all.Rows join body in bodies.Rows on one.Number equals body.Number select new IsBody(one, body);

    [Rule]
    static Facts<Effect> Effects(Table<SaidEffect> all) =>
        from one in all.Rows
        from block in one.Block.IsBlock
        select new Effect(block, one.Number, one.Head, one.Do, one.Kind, one.From, one.X, one.Y, one.Z, one.Opens is { } opens ? opens.IsBlock : null);

    [Rule]
    static Facts<IsEffect> OfEffects(Table<SaidEffect> all, Table<Effect> effects) =>
        from one in all.Rows
        from block in one.Block.IsBlock
        join effect in effects.Rows on new { Block = block, one.Number } equals new { effect.Block, effect.Number }
        select new IsEffect(one, effect);

    [Rule] static Facts<HasTurns> Turns(Table<Effect> effects) => from effect in effects.Rows where effect.Do is Act.Forever or Act.OverCount select new HasTurns(effect.Block.Body);

    [Rule] static Facts<Setting> Settings(Table<SaidSetting> all) => from one in all.Rows from body in one.Body.IsBody select new Setting(body, one.Order);

    [Rule]
    static Facts<IsSetting> OfSettings(Table<SaidSetting> all, Table<Setting> settings) =>
        from one in all.Rows from body in one.Body.IsBody join setting in settings.Rows on new { Body = body, one.Order } equals new { setting.Body, setting.Order } select new IsSetting(one, setting);

    [Rule] static Facts<IsGivenIn> Given(Table<SaidStanding> all) => from one in all.Rows from setting in one.In.IsSetting select new IsGivenIn(setting, one.Node);

    [Rule] static Facts<Defines> Definitions(Table<SaidDefinition> all) => from one in all.Rows from setting in one.In.IsSetting select new Defines(setting, one.Variable, one.Is);

    [Rule] static Facts<IsOwnIn> Own(Table<SaidRow> all) => from one in all.Rows from setting in one.In.IsSetting select new IsOwnIn(setting, one.Variable);

    [Rule] static Facts<SeenAt> Places(Table<SaidPlacement> all) => from one in all.Rows from setting in one.In.IsSetting select new SeenAt(setting, one.At.Table, one.At);

    [Rule] static Facts<CallsTo> Calls(Table<SaidCallee> all) => from one in all.Rows from setting in one.In.IsSetting select new CallsTo(setting, one.Call, one.Number);

    [Rule] static Facts<LooksAt> Looks(Table<SaidGrowing> all) => from one in all.Rows from setting in one.In.IsSetting select new LooksAt(setting, one.Node, one.At);

    [Rule] static Facts<LaidOut> Shapes(Table<TypeShape> all) => from one in all.Rows select new LaidOut(one.Type, one);

    [Rule]
    static Facts<FieldFrom> Fields(Table<Node> nodes, Table<FieldPlace> fields) =>
        from node in nodes.Rows
        where node.Kind == NodeKind.FieldOf
        from value in node.First from type in value.Type from name in node.Name
        join field in fields.Rows on new { Struct = type, Field = name } equals new { field.Struct, field.Field }
        select new FieldFrom(node, field.First);

    [Rule] static Facts<PartCount> Parts(Table<Inside> all) => from one in all.Rows where one.Of.Kind is NodeKind.Call or NodeKind.Make select new PartCount(one.Of, one.Place + 1);
}

[Repeat(BoundedBy = "how deep blocks are")]
static class Blocking
{
    [Rule] static Facts<Block> Outermost(Table<SaidBlock> all) => from one in all.Rows where one.Outer is null from body in one.Body.IsBody select new Block(body, one.Place, null, one.From, one.Loops, one.Depth);

    [Rule]
    static Facts<Block> Inner(Table<SaidBlock> all) =>
        from one in all.Rows from outer in one.Outer from known in outer.IsBlock from body in one.Body.IsBody select new Block(body, one.Place, known, one.From, one.Loops, one.Depth);

    [Rule]
    static Facts<IsBlock> Found(Table<SaidBlock> all, Table<Block> blocks) =>
        from one in all.Rows from body in one.Body.IsBody join block in blocks.Rows on new { Body = body, one.Place } equals new { block.Body, block.Place } select new IsBlock(one, block);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class NeedingValues
{
    [Rule]
    static Facts<NeededIn> Asked(Table<Recorded> all) =>
        from one in all.Rows from said in one.In from setting in said.IsSetting from node in one.Node where !setting.IsGivenIn.Contains(node) select new NeededIn(setting, node);

    [Rule]
    static Facts<NeededIn> Parts(Table<NeededIn> all, Table<Inside> parts) =>
        from one in all join part in parts.Rows on one.Node equals part.Of where !one.In.IsGivenIn.Contains(part.Part) select new NeededIn(one.In, part.Part);

    [Rule]
    static Facts<NeededIn> Definitions(Table<NeededIn> all, Table<Defines> definitions) =>
        from one in all
        join definition in definitions on new { one.In, Variable = one.Node } equals new { definition.In, definition.Variable }
        where !one.In.IsGivenIn.Contains(definition.Is)
        select new NeededIn(one.In, definition.Is);
}
