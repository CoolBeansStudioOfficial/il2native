using Canopy;
using Canopy.Examples.Coverage;

namespace CanopyTests;

/// <summary>Groups of rows that lead to each other, in graphs that are hard in different ways.</summary>
public class CollapseTests
{
    internal static Collapsed.Input Graph(int nodes, IEnumerable<(int From, int To)> links, int seed)
    {
        var input = new Collapsed.Input();
        var rows = input.Node.AddRange([.. Enumerable.Range(0, nodes).Select(i => new Node(null, Kind.Leaf, i, Canopy.Range<byte>.Empty))]);
        var random = new Random(seed);
        input.Link.AddRange([.. links.Select(l => new Link(random.Next(50) == 0 ? null : rows[l.From], rows[l.To], random.Next(50) != 0))]);
        return input;
    }

    [Fact]
    public void Small_graphs_mean_the_same_in_the_plan()
    {
        for (var seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            var nodes = random.Next(1, 12);
            var input = Graph(nodes, Enumerable.Range(0, random.Next(20)).Select(_ => (random.Next(nodes), random.Next(nodes))), seed);
            var expected = Agreement.Run(typeof(Collapsed), input, Device.Scalar);
            Agreement.Check(typeof(Collapsed), expected, seed);
            foreach (var device in Devices.For(nodes)) Agreement.Same(typeof(Collapsed), expected, Agreement.Run(typeof(Collapsed), input, device), $"seed {seed}, {device.Name}");
        }
    }

    [Theory]
    [InlineData("sparse")]
    [InlineData("dense")]
    [InlineData("chain")]
    [InlineData("chain in any order")]
    [InlineData("ring in any order")]
    [InlineData("many rings")]
    public void Large_graphs_agree(string shape)
    {
        const int Nodes = 100_000;
        var random = new Random(1);
        var order = Enumerable.Range(0, Nodes).ToArray();
        if (shape.Contains("any order")) random.Shuffle(order);
        IEnumerable<(int, int)> links = shape switch
        {
            "sparse" => Enumerable.Range(0, Nodes * 5 / 4).Select(_ => (random.Next(Nodes), random.Next(Nodes))),
            "dense" => Enumerable.Range(0, Nodes * 4).Select(_ => (random.Next(Nodes), random.Next(Nodes))),
            "many rings" => Enumerable.Range(0, Nodes * 3 / 2).Select(i => i < Nodes ? (i, i % 7 == 6 ? i - 6 : Math.Min(i + 1, Nodes - 1)) : (random.Next(Nodes / 2), Nodes / 2 + random.Next(Nodes / 2))),
            _ => Enumerable.Range(0, shape[0] == 'r' ? Nodes : Nodes - 1).Select(i => (order[i], order[(i + 1) % Nodes])),
        };
        var input = Graph(Nodes, links, 2);
        var expected = Agreement.Run(typeof(Collapsed), input, Device.Scalar);
        foreach (var device in Devices.Parallel.Append(Device.Cores)) Agreement.Same(typeof(Collapsed), expected, Agreement.Run(typeof(Collapsed), input, device), $"{shape}, {device.Name}");
    }
}
