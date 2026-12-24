using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Reading;

// Whether a description is large, so that it is called and not put where it is called: it is if it has more nodes than a few, counted as
// often as each is in it. Only one that is put there lets what it reads be solved with the rest.

/// <summary>The most nodes that a description may have to be put where it is called.</summary>
static class Sizes
{
    internal const int Small = 32;

    internal static int Capped(int size) => size > Small ? Small + 1 : size;
}

/// <summary>A part by its number among all, those of a node after each other.</summary>
[Fact(Combine.Any)] public readonly partial record struct SizedPart(Ref<Inside> Part, int Number);

[Fact(Combine.Min)] public readonly partial record struct FirstSized(Ref<Node> Node, int Number);

[Fact(Combine.Max)] public readonly partial record struct LastSized(Ref<Node> Node, int Number);

[Fact(Combine.Any)] public readonly partial record struct HasSized(Ref<Node> Node);

/// <summary>How many nodes a node is, at most one more than few.</summary>
[Fact(Combine.Only, Nesting = 4000)] public readonly partial record struct NodeSize(Ref<Node> Node, int Size);

/// <summary>A node with its parts up to the one with this number.</summary>
[Fact(Combine.Only, Nesting = 4000)] public readonly partial record struct SizeUpTo(Ref<Node> Node, int Number, int Size);

[Fact(Combine.Any)] public readonly partial record struct IsLargeRoot(Ref<Owner> Owner);

[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Rules.Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(byte)],
    Stages = [typeof(SizingStage)],
    Outputs = [typeof(IsLargeRoot)])]
public static partial class NodeSizes;

[Stage(Reads = [typeof(Node), typeof(Inside), typeof(Owner)], Rules = [typeof(Adding)])]
public static class SizingStage
{
    [Rule]
    static Facts<SizedPart> Numbered(Table<Inside> parts) =>
        from one in (from part in parts.Rows orderby part.Of, part.Role, part.Place, part select part).Number()
        select new SizedPart(one.Row, one.Position);

    [Rule] static Facts<FirstSized> First(Table<SizedPart> all) => from one in all select new FirstSized(one.Part.Of, one.Number);

    [Rule] static Facts<LastSized> Last(Table<SizedPart> all) => from one in all select new LastSized(one.Part.Of, one.Number);

    [Rule] static Facts<HasSized> Some(Table<Inside> parts) => from part in parts.Rows select new HasSized(part.Of);

    [Rule]
    static Facts<IsLargeRoot> Large(Table<Owner> owners, Table<NodeSize> sizes) =>
        from owner in owners.Rows join size in sizes on owner.Root equals size.Node where size.Size > Sizes.Small select new IsLargeRoot(owner);
}

[Repeat(BoundedBy = "how deep nodes are")]
static class Adding
{
    [Rule]
    static Facts<NodeSize> Leaves(Table<Node> nodes) =>
        from node in nodes.Rows where !node.HasSized select new NodeSize(node, 1);

    [Rule]
    static Facts<SizeUpTo> Begin(Table<SizedPart> all, Table<NodeSize> sizes) =>
        from one in all
        where one.Part.Of.FirstSized == one.Number
        join size in sizes on one.Part.Part equals size.Node
        select new SizeUpTo(one.Part.Of, one.Number, Sizes.Capped(1 + size.Size));

    [Rule]
    static Facts<SizeUpTo> Next(Table<SizeUpTo> all, Table<SizedPart> parts, Table<NodeSize> sizes) =>
        from one in all
        join part in parts on one.Number + 1 equals part.Number
        where part.Part.Of == one.Node
        join size in sizes on part.Part.Part equals size.Node
        select new SizeUpTo(one.Node, part.Number, Sizes.Capped(one.Size + size.Size));

    [Rule]
    static Facts<NodeSize> Whole(Table<SizeUpTo> all) => from one in all where one.Node.LastSized == one.Number select new NodeSize(one.Node, one.Size);
}

/// <summary>Has rules say whether a description is large.</summary>
static class Sizing
{
    public static bool IsLarge(Description description, Model model)
    {
        var input = new NodeSizes.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, model.Table, name => model.Declaration(new(name)));
        _ = new Flat(names, (input.Node, input.Inside, input.Together, input.Owner), [], [description], null, out _);
        var result = OwnRules.Finish(options => NodeSizes.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        return output.IsLargeRoot.Count > 0;
    }
}
