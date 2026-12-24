using Canopy.Compiler.Solving;

namespace CanopyTests;

/// <summary>Steps are put into as few passes as there can be.</summary>
public class FusedTests
{
    static (int Over, IReadOnlyList<int> Needs)[] Steps(int seed, int most, int kinds, double links)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, random.Next(1, most + 1)).Select(i => (random.Next(-1, kinds), (IReadOnlyList<int>)[.. Enumerable.Range(0, i).Where(_ => random.NextDouble() < links)]))];
    }

    /// <summary>The number of passes, if each step comes after what it needs.</summary>
    static int PassesOf((int Over, IReadOnlyList<int> Needs)[] steps, IReadOnlyList<int> levels)
    {
        for (var i = 0; i < steps.Length; i++) Assert.All(steps[i].Needs, n => Assert.True(levels[n] < levels[i]));
        return steps.Zip(levels).Where(s => s.First.Over >= 0).Select(s => (s.First.Over, s.Second)).Distinct().Count();
    }

    /// <summary>The fewest passes, found by trying everything.</summary>
    static int Fewest((int Over, IReadOnlyList<int> Needs)[] steps)
    {
        var need = steps.Select(s => s.Needs.Aggregate(0, (all, n) => all | (1 << n))).ToArray();
        var (all, seen) = ((1 << steps.Length) - 1, new HashSet<int>());
        List<int> now = [Alone(0)];
        for (var passes = 0; ; passes++)
        {
            if (now.Contains(all)) return passes;
            now = [.. now.SelectMany(done => steps.Select(s => s.Over).Where(o => o >= 0).Distinct().Select(over => Alone(done | Ready(done, over)))).Where(seen.Add)];
        }

        int Ready(int done, int over) => Enumerable.Range(0, steps.Length).Where(i => steps[i].Over == over && (need[i] & ~done) == 0).Aggregate(0, (ready, i) => ready | (1 << i));

        int Alone(int done)
        {
            for (var next = done | Ready(done, -1); ; next = done | Ready(done, -1))
            {
                if (next == done) return done;
                done = next;
            }
        }
    }

    [Theory]
    [InlineData(0.08)]
    [InlineData(0.15)]
    [InlineData(0.3)]
    public void No_order_takes_fewer_passes(double links)
    {
        for (var seed = 0; seed < 60; seed++)
        {
            var steps = Steps(seed, 13, 2 + seed % 4, links);
            Assert.Equal(Fewest(steps), PassesOf(steps, Fused.Levels(steps, new([], [], [])).Levels));
        }
    }

    /// <summary>More steps than one window holds, each of which goes over other rows than the one before it, which it needs.</summary>
    [Fact]
    public void A_long_chain_takes_a_pass_for_each_step()
    {
        (int, IReadOnlyList<int>)[] chain = [.. Enumerable.Range(0, 300).Select(i => (i % 2, (IReadOnlyList<int>)(i == 0 ? [] : [i - 1])))];
        Assert.Equal(300, PassesOf(chain, Fused.Levels(chain, new([], [], [])).Levels));
    }

    /// <summary>Nothing can try all orders of these.</summary>
    [Fact]
    public void Tangled_steps_are_put_in_a_good_order()
    {
        var random = new Random(1);
        (int, IReadOnlyList<int>)[] tangled = [.. Enumerable.Range(0, 100).Select(i => (random.Next(40), (IReadOnlyList<int>)[.. Enumerable.Range(0, i).Where(_ => random.NextDouble() < 0.03)]))];
        Assert.InRange(PassesOf(tangled, Fused.Levels(tangled, new([], [], [])).Levels), 40, 70);
    }
}
