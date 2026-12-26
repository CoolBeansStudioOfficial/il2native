using Canopy;
using Canopy.Examples;

namespace CanopyTests;

/// <summary>Sections 6 and 2.5 of CANOPY.md: the cost report.</summary>
public class CostTests
{
    static Encoded.Input Ops(int size)
    {
        var input = new Encoded.Input();
        input.Method.Add(new(default, input.Op.AddRange([.. Enumerable.Range(0, size).Select(i => new Op((OpKind)(i % 3)))])));
        return input;
    }

    /// <summary>Section 6: "For each rule, on each device: rows, rounds, states, memory". Scalar gives neither states nor memory.</summary>
    [Fact]
    public void Scalar_tells_states_and_memory()
    {
        var costs = Encoded.Run(Ops(100), Device.Scalar).Costs;
        Assert.Equal(2, costs.Single(c => c.Rule.EndsWith("InsideTry")).States);
        Assert.All(costs, c => Assert.True(c.Memory > 0, c.Rule));
    }

    /// <summary>Section 6: the rows of every rule, also of one that was solved away, on every device.</summary>
    [Fact]
    public void Every_rule_has_its_rows()
    {
        var expected = Encoded.Run(Ops(1000), Device.SingleCore, new() { Unsolved = true }).Costs.Where(c => !c.Rule.Contains(' ')).ToDictionary(c => c.Rule, c => c.Rows);
        foreach (var device in Devices.Parallel.Prepend(Device.Scalar))
        {
            foreach (var isUnsolved in (bool[])[false, true])
            {
                var costs = Encoded.Run(Ops(1000), device, new() { Unsolved = isUnsolved }).Costs;
                Assert.All(costs, c => Assert.True(c.Rows >= 0, $"{device.Name}: {c}"));
                foreach (var (rule, rows) in expected) Assert.Equal(rows, costs.Where(c => c.Rule == rule).Sum(c => c.Rows));
            }
        }
    }

    /// <summary>Section 6: "for each rule ... the kernel it was merged into". Rules that were solved away are not in the report.</summary>
    [Fact]
    public void A_solved_run_names_every_rule()
    {
        foreach (var device in Devices.Parallel)
        {
            var costs = Encoded.Run(Ops(100), device).Costs;
            Assert.True(costs.Count == 3, $"{device.Name}: {string.Join(", ", costs.Select(c => c.Rule))}");
        }
    }

    /// <summary>Section 6: time of each rule. The commands of a repeat whose facts spread belong to no rule, so all of it says zero.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_repeat_has_a_time(bool isUnsolved)
    {
        const int Size = 200_000;
        var input = new Specification.Input();
        var all = input.Method.Reserve(Size);
        for (var i = 0; i < Size; i++) input.Method[all[i]] = new(new(0, i), Range<Op>.Empty);
        for (var i = 1; i < Size; i++) input.Call.Add(new(all[i / 2], all[i]));
        input.Root.Add(new(all[0]));
        foreach (var device in Devices.Parallel)
        {
            RunResult<Specification.Output> result;
            RunOptions? options = new() { Unsolved = isUnsolved, TimeRules = true };
            do
            {
                result = Specification.Run(input, device, options);
                options = result.Next;
            }
            while (result.Status == RunStatus.NeedsMoreRounds);

            Assert.Equal(RunStatus.Done, result.Status);
            var reach = result.Costs.Where(c => c.Rule.Contains("Reachability")).ToList();
            Assert.NotEmpty(reach);
            Assert.True(reach.Any(c => c.Time > TimeSpan.Zero), $"{device.Name}: {string.Join(", ", reach)}");
        }
    }
}
