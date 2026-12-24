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

    /// <summary>Rounds are recorded before a run, and one that needs more begins again. Along chains that branch rows only learn step by step, so chains are taken out first.</summary>
    [Fact]
    public void Chains_that_branch_take_few_rounds()
    {
        const int Nodes = 400_000;
        var input = Graph(Nodes, Enumerable.Range(0, Nodes - 4).Select(i => i % 4 == 3 ? (i - 3, i + 1) : (i, i + 1)), 2);
        var tries = Devices.Parallel.Select(d => (d.Name, Count: TriesOn(d))).ToList();
        Assert.True(tries.All(t => t.Count <= 3), string.Join(", ", tries.Select(t => $"{t.Name}: {t.Count} tries")));

        int TriesOn(Device device)
        {
            for (var tries = 1; ; tries++)
            {
                var result = typeof(Collapsed).GetMethod("Run")!.Invoke(null, [input, device, new RunOptions()])!;
                if (!RunStatus.NeedsMoreRounds.Equals(result.GetType().GetProperty("Status")!.GetValue(result))) return tries;
            }
        }
    }

    [Theory]
    [InlineData("sparse")]
    [InlineData("dense")]
    [InlineData("chain")]
    [InlineData("chain in any order")]
    [InlineData("ring in any order")]
    [InlineData("many rings")]
    [InlineData("chain both ways")]
    [InlineData("ladder both ways in any order")]
    [InlineData("ladder both ways")]
    [InlineData("comb both ways")]
    [InlineData("comb")]
    [InlineData("groups along a chain")]
    [InlineData("groups along a chain in any order")]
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
            _ when shape.StartsWith("ladder", StringComparison.Ordinal) => Enumerable.Range(0, Nodes - 2).SelectMany(i => i % 2 == 0 ? new[] { (order[i], order[i + 1]), (order[i], order[i + 2]) } : [(order[i], order[i + 2])]),

            // Of 50 rows ten are a ring, four are linked both ways, one leads nowhere, and the others only lead on.
            _ when shape.StartsWith("groups", StringComparison.Ordinal) => Enumerable.Range(0, Nodes - 1).SelectMany(i => (i % 50) switch
            {
                9 => new[] { (order[i], order[i - 9]), (order[i], order[i + 1]) },
                20 or 21 or 22 => [(order[i], order[i + 1]), (order[i + 1], order[i])],
                30 => [(order[i], order[i + 1]), (order[i], order[i + 2])],
                31 => [],
                _ => [(order[i], order[i + 1])],
            }),
            _ when shape.StartsWith("comb", StringComparison.Ordinal) => Enumerable.Range(0, Nodes - 4).Select(i => i % 4 == 3 ? (i - 3, i + 1) : (i, i + 1)),
            _ => Enumerable.Range(0, shape[0] == 'r' ? Nodes : Nodes - 1).Select(i => (order[i], order[(i + 1) % Nodes])),
        };
        if (shape.Contains("both ways")) links = links.SelectMany(l => new[] { l, (l.Item2, l.Item1) }).ToList();
        var input = Graph(Nodes, links, 2);
        var expected = Agreement.Run(typeof(Collapsed), input, Device.Scalar);
        foreach (var device in Devices.Parallel.Append(Device.Cores)) Agreement.Same(typeof(Collapsed), expected, Agreement.Run(typeof(Collapsed), input, device), $"{shape}, {device.Name}");
    }
}
