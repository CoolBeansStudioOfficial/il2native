using System.Numerics;

namespace Canopy.Examples.Coverage;

// One rule for each part of the language that the specification's own examples leave out.

public enum Kind : byte { Leaf, Branch, Barrier }

public enum Level { Low, Middle, High }

public readonly record struct Flags(bool Seen, Level Level);

/// <summary>A node of a forest.</summary>
[Table] public readonly partial record struct Node(Ref<Node>? Parent, Kind Kind, int Weight, Range<byte> Name);

[Table] public readonly partial record struct Edge(Ref<Node> From, Ref<Node> To, int Length);

[Table] public readonly partial record struct Step(Ref<Step>? Next, bool IsStart);

[Fact(Combine.Any)] public readonly partial record struct Heavy(Ref<Node> Node);
[Fact(Combine.All)] public readonly partial record struct Quiet(Ref<Node> Node, bool Value);
[Fact(Combine.Min)] public readonly partial record struct Distance(Ref<Node> Node, int Length);
[Fact(Combine.Union, Limit = 2)] public readonly partial record struct Sources(Ref<Node> Node, Ref<Node> Source);
[Fact(Combine.Union)] public readonly partial record struct ReachedFrom(Ref<Node> Node, Ref<Node> Source);
[Fact(Combine.Sum)] public readonly partial record struct WeightOf(Kind Kind, long Total);
[Fact(Combine.Only)] public readonly partial record struct Rank(Ref<Node> Node, int Position);
[Fact(Combine.Only)] public readonly partial record struct Offset(Ref<Node> Node, long Bytes);
[Fact(Combine.Only)] public readonly partial record struct State(Ref<Node> Node, Flags Flags);
[Fact(Combine.Max)] public readonly partial record struct Below(Ref<Node> Node, Level Level);
[Fact(Combine.Only)] public readonly partial record struct End(Ref<Step> Step, Ref<Step> Last, int Count);
[Fact(Combine.Any)] public readonly partial record struct Passed(Ref<Step> Step);
[Fact(Combine.Only)] public readonly partial record struct Group(Kind Kind, bool Large, int Count);
[Fact(Combine.Only)] public readonly partial record struct Mixed(Ref<Node> Node, uint Bits);
[Fact(Combine.Any)] public readonly partial record struct Siblings(Ref<Node> First, Ref<Node> Second);
[Fact(Combine.Any)] public readonly partial record struct Unreached(Ref<Node> Node);
[Fact(Combine.Any)] public readonly partial record struct Vowel(Ref<Node> Node, bool Upper);
[Fact(Combine.Any)] public readonly partial record struct Middle(Ref<Node> Node, int At, byte Letter, int Other);

[Stage(Reads = [typeof(Node), typeof(Edge), typeof(byte)])]
public static class Facts
{
    [Rule] static Facts<Heavy> HeavyNodes(Table<Node> nodes) =>
        from node in nodes.Rows where node.Weight > 10 select new Heavy(node);

    [Rule] static Facts<Quiet> QuietNodes(Table<Edge> edges) =>
        from edge in edges select new Quiet(edge.From, edge.Length < 5 && !edge.To.Heavy);

    [Rule] static Facts<WeightOf> Weights(Table<Node> nodes) =>
        from node in nodes select new WeightOf(node.Kind, node.Weight);

    [Rule] static Facts<Siblings> SiblingPairs(Table<Node> nodes) =>
        from first in nodes.Rows
        from parent in first.Parent
        join second in nodes.Rows on new { Parent = (Ref<Node>?)parent, first.Kind } equals new { second.Parent, second.Kind }
        where first != second
        select new Siblings(first, second);

    [Rule] static Facts<Group> Groups(Table<Node> nodes) =>
        from node in nodes
        group node by node.Kind into kind
        select new Group(kind.Key, kind.Max(n => n.Weight) > 20, kind.Count());

    [Rule] static Facts<Rank> Ranks(Table<Node> nodes) =>
        from place in (from node in nodes.Rows orderby node.Weight descending, node select node).Number()
        select new Rank(place.Row, place.Position);

    [Rule] static Facts<Offset> Offsets(Table<Node> nodes) =>
        from place in (from node in nodes.Rows orderby node select node).RunningTotal(node => node.Name.Count)
        select new Offset(place.Row, place.Before);

    // Where the part is not all there, only what is there counts.
    [Rule] static Facts<Middle> Middles(Table<Node> nodes) =>
        from node in nodes.Rows
        from letter in node.Name.Part(node.Weight % 7 - 2, 3).Rows
        select new Middle(node, node.Name.IndexOf(letter) ?? -1, letter.Value, node.Name.Part(2, 1).IndexOf(letter) ?? -1);

    [Rule] static Facts<Vowel> Vowels(Table<Node> nodes) =>
        from node in nodes.Rows
        from letter in node.Name
        where IsVowel(letter)
        select new Vowel(node, letter < 97);

    [Rule] static Facts<Mixed> Bits(Table<Node> nodes) =>
        from node in nodes.Rows select new Mixed(node, Mix((uint)node.Weight, node.Kind));

    static bool IsVowel(byte letter) => (letter | 32) is 97 or 101 or 105 or 111 or 117;

    static uint Mix(uint value, Kind kind)
    {
        for (var i = 0; i < 4; i++)
        {
            if (value == 0) break;
            value ^= BitOperations.RotateLeft(value, 7) * 31;
            switch (kind)
            {
                case Kind.Branch:
                    value += (uint)i;
                    break;
                case Kind.Barrier when i > 1:
                    return Arithmetic.Divide(value, (uint)i - 2, ifZero: 9);
                default:
                    value--;
                    break;
            }
        }

        return value / 3;
    }

}

[Stage(Reads = [typeof(Node), typeof(Edge), typeof(Step), typeof(Heavy), typeof(Quiet)])]
public static class Structures
{
    static class Trees
    {
        // What the nodes above say, unless a barrier lies between.
        [Rule] static Facts<State> FromAbove(Table<Node> nodes) =>
            from step in nodes.SolveDown(
                node => node.Parent, new Flags(false, Level.Low), (Ref<Node> node, Flags above) => node.Kind switch
                {
                    Kind.Barrier => new Flags(false, Level.Low),
                    Kind.Branch  => above with { Seen = true, Level = node.Heavy ? Level.High : Level.Middle },
                    _            => above,
                })
            select new State(step.Row, step.After);

        [Rule] static Facts<Below> FromBelow(Table<Node> nodes) =>
            from step in nodes.SolveUp(
                node => node.Parent, Level.Low, (all, child) => child == Level.Low ? all : child,
                (Ref<Node> node, Level children) => node.Heavy ? Level.High : children)
            select new Below(step.Row, step.After);

        [Rule] static Facts<End> Ends(Table<Step> steps) =>
            from chain in steps.Follow(step => step.Next) select new End(chain.Row, chain.End, chain.Steps);

        [Rule] static Facts<Passed> Visited(Table<Step> steps) =>
            from step in steps.Follow(step => step.IsStart, step => step.Next) select new Passed(step);
    }

    [Repeat(BoundedBy = "the longest shortest path")]
    static class Paths
    {
        [Rule] static Facts<Distance> Begin(Table<Node> nodes) =>
            from node in nodes.Rows where node.Heavy select new Distance(node, 0);

        [Rule] static Facts<Distance> Continue(Table<Edge> edges) =>
            from edge in edges
            from length in edge.From.Distance
            where edge.Length >= 0
            select new Distance(edge.To, Arithmetic.AddSaturating(length, edge.Length));

        [Rule] static Facts<Sources> BeginSources(Table<Node> nodes) =>
            from node in nodes.Rows where node.Heavy select new Sources(node, node);

        [Rule] static Facts<Sources> PassSources(Table<Edge> edges) =>
            from edge in edges
            from source in edge.From.Sources
            select new Sources(edge.To, source);

        [Rule] static Facts<ReachedFrom> AllSources(Table<Edge> edges) =>
            from edge in edges
            from source in edge.From.Sources
            where !edge.To.Quiet || edge.To.Sources.IsUnknown
            select new ReachedFrom(edge.To, source);
    }
}

[Stage(Reads = [typeof(Node), typeof(byte), typeof(Distance), typeof(Rank), typeof(ReachedFrom)])]
public static class Results
{
    [Rule] static Facts<Unreached> NeverReached(Table<Node> nodes) =>
        from node in nodes.Rows where node.Distance is null select new Unreached(node);

    // Each node's name and number after their length, as formats often want it.
    static Write Body(Ref<Node> node, int number)
    {
        var name = Write.Bytes(node.Name);
        if (node.Kind == Kind.Barrier) return Write.Text("a barrier: ä€") + name;
        return name + node.Kind switch
        {
            Kind.Leaf when number > 100 => Write.UInt32((uint)number),
            Kind.Leaf => Write.Signed(number * 100L - 5000),
            _ => Write.Unsigned((ulong)(uint)(number * number)) + Write.Byte(1),
        };
    }

    [Rule] static Facts<Sized> Sizes(Table<Node> nodes) =>
        from node in nodes.Rows select new Sized(node, Body(node, node.Weight).Size);

    [Rule] static Bytes Bodies(Table<Node> nodes) =>
        (from node in nodes.Rows
         let body = Body(node, node.Weight)
         orderby node
         select new { size = body.Size, body })
        .WriteBytes(row => Write.Unsigned((ulong)row.size) + row.body);

    // Too large to be put wherever it is called.
    static Write Report(Ref<Node> node, bool isShort)
    {
        var distance = node.Distance is { } known ? Write.Text(" at ") + Write.Signed(known) : Write.Text(" out of reach");
        return node.Kind switch
        {
            Kind.Leaf => Write.Text("leaf ") + Write.Bytes(node.Name) + distance,
            Kind.Barrier when isShort => Write.Text("|"),
            Kind.Barrier => Write.Text("a barrier that nothing passes, ") + Body(node, 3) + distance,
            _ => (isShort ? Write.Nothing : Write.Text("other ")) + Body(node, node.Weight) + (node.Weight < 0 ? Write.Text("\"below\"\n") : distance),
        };
    }

    [Rule] static Bytes Reports(Table<Node> nodes) =>
        (from node in nodes.Rows orderby node.Rank ?? 0, node select node)
        .WriteBytes(node => Write.Unsigned((ulong)Report(node, false).Size) + Report(node, false) + (node.Weight > 9 ? Report(node, true) : Write.Text(";")));

    [Rule] static Bytes Listing(Table<ReachedFrom> reached) =>
        (from row in reached
         let distance = row.Node.Distance ?? -1
         orderby row.Node.Rank ?? 0, row.Node, row.Source
         select new { row.Node, distance })
        .WriteBytes(row => Write.Unsigned((ulong)row.Node.Name.Count) + Write.Bytes(row.Node.Name) + Write.Signed(row.distance)
            + (row.Node.Kind == Kind.Leaf ? Write.Nothing : Write.UInt16(0x0102) + Write.Byte((byte)row.Node.Kind)));
}

[Fact(Combine.Sum)] public readonly partial record struct Sized(Ref<Node> Node, long Bytes);
[Fact(Combine.Union, Limit = 2)] public readonly partial record struct Neighbours(Ref<Node> Node, Ref<Node> Near);
[Fact(Combine.Union)] public readonly partial record struct Lengths(Ref<Node> Node, int Length);
[Fact(Combine.Max)] public readonly partial record struct Longest(Ref<Node> Node, int Length);
[Fact(Combine.Any)] public readonly partial record struct Near(Ref<Node> Node, Ref<Node> Other, int Length);
[Fact(Combine.Only)] public readonly partial record struct Total(long Weight);
[Fact(Combine.Only)] public readonly partial record struct Families(Ref<Node>? Parent, Kind Kind, int Count);

/// <summary>Sets, extremes and written bytes, without trees or repeats.</summary>
[Stage(Reads = [typeof(Node), typeof(Edge), typeof(byte), typeof(Quiet), typeof(Rank)])]
public static class Sets
{
    [Rule] static Facts<Neighbours> Neighbour(Table<Edge> edges) =>
        from edge in edges select new Neighbours(edge.From, edge.To);

    [Rule] static Facts<Lengths> EdgeLengths(Table<Edge> edges) =>
        from edge in edges where edge.Length > 0 select new Lengths(edge.From, edge.Length);

    [Rule] static Facts<Longest> LongestEdge(Table<Lengths> lengths) =>
        from row in lengths select new Longest(row.Node, row.Length);

    [Rule] static Facts<Near> Nearby(Table<Node> nodes) =>
        from node in nodes.Rows
        let near = node.Neighbours
        from other in near
        from length in node.Lengths
        where !near.IsUnknown || node.Lengths.Contains(length + 1)
        select new Near(node, other, length);

    [Rule] static Facts<Total> WholeWeight(Table<Node> nodes) =>
        from node in nodes group node by 1 into all select new Total(all.Sum(n => (long)n.Weight));

    [Rule] static Facts<Families> CountFamilies(Table<Node> nodes) =>
        from node in nodes group node by new { node.Parent, node.Kind } into family select new Families(family.Key.Parent, family.Key.Kind, family.Count());

    [Rule] static Bytes Text(Table<Node> nodes) =>
        (from node in nodes.Rows orderby node.Rank ?? 0 descending, node select node)
        .WriteBytes(node => Write.Unsigned((ulong)node.Name.Count) + Write.Bytes(node.Name) + Write.Signed(node.Longest ?? -1)
            + (node.Quiet ? Write.Bytes(node.Name) + Write.UInt64((ulong)(long)node.Weight) : Write.Byte((byte)node.Kind)));

    [Rule] static Bytes Empty(Table<Node> nodes) =>
        (from node in nodes.Rows orderby node select node).WriteBytes(node => Write.Nothing);
}

/// <summary>The rules that every back end runs so far.</summary>
[Pipeline(
    Inputs = [typeof(Node), typeof(Edge), typeof(byte)],
    Stages = [typeof(Facts), typeof(Sets)],
    Outputs = [typeof(Heavy), typeof(Families), typeof(Neighbours), typeof(Near), typeof(WeightOf)])]
public static partial class Flat;

[Pipeline(
    Inputs = [typeof(Node), typeof(Edge), typeof(Step), typeof(byte)],
    Stages = [typeof(Facts), typeof(Structures), typeof(Results)],
    Outputs = [typeof(Heavy), typeof(Distance), typeof(Sources), typeof(Unreached)])]
public static partial class Everything;

[Table] public readonly partial record struct Link(Ref<Node>? From, Ref<Node> To, bool Counts);
[Fact(Combine.Only)] public readonly partial record struct Together(Ref<Node> Node, Ref<Node> First);
[Fact(Combine.Sum)] public readonly partial record struct Size(Ref<Node> First, int Members);

/// <summary>Groups of nodes that lead to each other.</summary>
[Stage(Reads = [typeof(Node), typeof(Link)])]
public static class Collapsing
{
    [Rule] static Facts<Together> Groups(Table<Link> links) =>
        from member in links.Collapse(link => link.Counts ? link.From : null, link => link.To)
        select new Together(member.Row, member.Group);

    [Rule] static Facts<Size> Sizes(Table<Together> together) =>
        from member in together select new Size(member.First, 1);
}

[Pipeline(Inputs = [typeof(Node), typeof(Link), typeof(byte)], Stages = [typeof(Collapsing)], Outputs = [typeof(Together), typeof(Size)])]
public static partial class Collapsed;

/// <summary>A type that takes at most two arguments, as the types of a program do.</summary>
[Table] public readonly partial record struct Shape(int Arguments);

/// <summary>Where something of one type is found, something of the second is made from it.</summary>
[Table] public readonly partial record struct Use(Ref<Shape> Of, Ref<Shape> Makes);

/// <summary>A type with its arguments, which are such types too.</summary>
[Fact(Combine.Any, Nesting = 4)] public readonly partial record struct Instance(Ref<Shape> Shape, Ref<Instance>? First, Ref<Pair>? Rest);

[Fact(Combine.Only, Nesting = 4)] public readonly partial record struct Pair(Ref<Instance> Left, Ref<Instance> Right, int Weight);

[Fact(Combine.Any)] public readonly partial record struct Used(Ref<Instance> Instance);
[Fact(Combine.Min)] public readonly partial record struct Cheapest(Ref<Instance> Instance, int Cost);
[Fact(Combine.Union)] public readonly partial record struct Parts(Ref<Instance> Whole, Ref<Instance> Part);
[Fact(Combine.Only)] public readonly partial record struct Depth(Ref<Instance> Instance, int Nesting, int Weight);

[Stage(Reads = [typeof(Shape), typeof(Use)], Rules = [typeof(Making)])]
public static class Instances
{
    [Rule] static Facts<Depth> Depths(Table<Instance> instances) =>
        from instance in instances.Rows
        select new Depth(instance, instance.Nesting, instance.Rest is { } rest ? rest.Weight : -1);
}

[Repeat(BoundedBy = "how deep types are nested")]
static class Making
{
    [Rule] static Facts<Instance> Plain(Table<Shape> shapes) =>
        from shape in shapes.Rows where shape.Arguments == 0 select new Instance(shape, null, null);

    [Rule] static Facts<Instance> WithOne(Table<Instance> instances, Table<Use> uses) =>
        from instance in instances.Rows
        join use in uses on instance.Shape equals use.Of
        where use.Makes.Arguments == 1 && instance.Nesting < 3
        select new Instance(use.Makes, instance, null);

    [Rule] static Facts<Pair> Both(Table<Instance> instances) =>
        from instance in instances.Rows
        where instance.Used && instance.Nesting < 2
        from first in instance.First
        select new Pair(instance, first, instance.Nesting);

    [Rule] static Facts<Instance> WithTwo(Table<Pair> pairs, Table<Use> uses) =>
        from pair in pairs.Rows
        join use in uses on pair.Right.Shape equals use.Of
        where use.Makes.Arguments == 2 && pair.Nesting < 4
        select new Instance(use.Makes, pair.Left, pair);

    [Rule] static Facts<Used> Uses(Table<Instance> instances) =>
        from instance in instances.Rows where instance.Shape.Arguments != 1 || instance.Nesting > 0 select new Used(instance);

    [Rule] static Facts<Cheapest> Costs(Table<Instance> instances) =>
        from instance in instances.Rows select new Cheapest(instance, instance.Shape.Arguments + 1);

    [Rule] static Facts<Cheapest> CostsOfWhole(Table<Instance> instances) =>
        from instance in instances.Rows
        from first in instance.First
        from cost in first.Cheapest
        select new Cheapest(instance, Math.Min(cost, 2));

    [Rule] static Facts<Parts> Own(Table<Instance> instances) =>
        from instance in instances.Rows from first in instance.First select new Parts(instance, first);

    [Rule] static Facts<Parts> Inner(Table<Parts> parts) =>
        from part in parts from inner in part.Part.Parts select new Parts(part.Whole, inner);
}

[Pipeline(Inputs = [typeof(Shape), typeof(Use)], Stages = [typeof(Instances)], Outputs = [typeof(Instance), typeof(Pair), typeof(Depth), typeof(Cheapest), typeof(Parts)])]
public static partial class Nested;
