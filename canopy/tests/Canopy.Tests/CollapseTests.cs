using Canopy;
using Canopy.Examples.Coverage;

namespace CanopyTests;

/// <summary>Groups of rows that lead to each other, in graphs that are hard in different ways.</summary>
public class CollapseTests
{
    [Fact]
    public void Small_graphs_mean_the_same_in_the_plan()
    {
        for (var seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            var nodes = random.Next(1, 12);
            var input = Inputs.Graph(nodes, Enumerable.Range(0, random.Next(20)).Select(_ => (random.Next(nodes), random.Next(nodes))), seed);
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
        var input = Inputs.Graph(Nodes, Enumerable.Range(0, Nodes - 4).Select(i => i % 4 == 3 ? (i - 3, i + 1) : (i, i + 1)), 2);
        var tries = Devices.Parallel.Select(d => (d.Name, Count: TriesOn(d))).ToList();
        Assert.True(tries.All(t => t.Count <= 3), string.Join(", ", tries.Select(t => $"{t.Name}: {t.Count} tries")));

        int TriesOn(Device device)
        {
            RunOptions? options = new();
            for (var tries = 1; ; tries++)
            {
                var result = Collapsed.Run(input, device, options);
                if (result.Status != RunStatus.NeedsMoreRounds) return tries;
                options = result.Next;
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
    [Trait("Takes", "Long")]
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
        var input = Inputs.Graph(Nodes, links, 2);
        var expected = Agreement.Run(typeof(Collapsed), input, Device.Scalar);
        foreach (var device in Devices.Parallel.Append(Device.Cores)) Agreement.Same(typeof(Collapsed), expected, Agreement.Run(typeof(Collapsed), input, device), $"{shape}, {device.Name}");
    }

    // Where much waits, several cores also look from the other end of the links. Rows that are off before have a mark that is not one of being reached.
    [Fact]
    public void Many_links_split_the_same_on_several_cores()
    {
        const int Rows = 30_000, Links = 500_000;
        var random = new Random(1);
        var (from, to) = (new int[Links], new int[Links]);
        for (var i = 0; i < Links; i++)
        {
            // A third of the rows only lead into the rest, and a third are only led to.
            var (a, b) = (random.Next(Rows), random.Next(Rows));
            (from[i], to[i]) = (a % 3 == 2 ? a - 1 : a, b % 3 == 0 ? b + 1 : b);
            if (to[i] >= Rows) to[i] = 1;
        }

        var (one, several) = (new int[Rows], new int[Rows]);
        Canopy.Cpu.Components.Find(from, to, Links, one, Rows, new(1, int.MaxValue), new());
        Canopy.Cpu.Components.Find(from, to, Links, several, Rows, new(8, 1 << 10), new());
        Assert.Equal(one, several);
    }

    // Each row is named by the first one that it can be reached from, found by going over all links again and again. Rows that are in order of their lists need no lists to be made.
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void Joined_links_give_the_first_row_of_each_group_and_lists_of_rows_in_order_change_nothing(int cores)
    {
        const int Rows = 20_000;
        var random = new Random(2);
        foreach (var links in new[] { 0, 1, 100, 9_000, 200_000 })
        {
            var (from, to) = (new int[links], new int[links]);
            for (var i = 0; i < links; i++) (from[i], to[i]) = (random.Next(Rows / (1 + i % 3)), random.Next(Rows));
            var (right, found) = (Enumerable.Range(0, Rows).ToArray(), new int[Rows]);
            for (var isChanged = true; isChanged;)
            {
                isChanged = false;
                for (var i = 0; i < links; i++)
                {
                    var least = Math.Min(right[from[i]], right[to[i]]);
                    isChanged |= right[from[i]] != least || right[to[i]] != least;
                    right[from[i]] = right[to[i]] = least;
                }
            }

            // An end that is not a row belongs to nothing.
            var workers = new Canopy.Cpu.Workers(cores, 1 << 10);
            Canopy.Cpu.Components.Unite([.. from, -1, 3, Rows], [.. to, 5, Rows, -1], links + 3, found, Rows, workers);
            Assert.Equal(right, found);

            Array.Sort(from);
            var (places, starts, sorted) = (Rows / 2, new int[Rows / 2 + 1], new int[Rows / 2 + 1]);
            var expected = Canopy.Cpu.Lists.Make(new Canopy.Cpu.ByColumn(from, to), links, places, starts, n => new int[n], workers, new());
            var members = Canopy.Cpu.Lists.MakeSorted(from, to, links, places, sorted, n => new int[n], workers);
            Assert.Equal(starts, sorted);
            Assert.Equal(expected, members);
        }
    }
}
