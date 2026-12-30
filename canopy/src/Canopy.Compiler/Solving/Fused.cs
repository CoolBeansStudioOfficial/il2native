using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>Has Canopy's own rules put the steps of a pipeline into passes, as few as possible.</summary>
static class Fused
{
    /// <summary>
    /// Which steps are which rules and make which facts, by numbers, and for each thing that a rule computes again, which rule it is and which
    /// fact.
    /// </summary>
    public sealed record Computations(
        IReadOnlyList<(int Step, int Rule)> Rules, IReadOnlyList<(int Step, int Fact)> Facts, IReadOnlyList<(int Rule, int Fact)> Again);

    /// <summary>The steps in the order in which they are written, in their passes. Steps over the same rows with the same number can be one pass.</summary>
    /// <param name="steps">For each step the number of the rows it goes over, or -1, and the steps that it needs, which come before it.</param>
    /// <param name="again">What steps compute again: for each the steps that do so, and those that make it for others.</param>
    /// <param name="unchanged">The steps whose rules nothing has changed, and whether every row has a result.</param>
    /// <returns>The level of each step, the order, of what is computed again that which had better be read, for each step the first of its pass, and which steps stay as they were.</returns>
    public static (IReadOnlyList<int> Levels, IReadOnlyList<int> Order, IReadOnlyList<int> ToRead, IReadOnlyList<int> With, IReadOnlySet<int> Stays) Levels(
        IReadOnlyList<(int Over, IReadOnlyList<int> Needs)> steps, Computations again, IReadOnlyList<(int Step, bool IsOfEvery)>? unchanged = null) =>
        steps.Count == 0 ? ([], [], [], [], new HashSet<int>()) : Placed(steps, again, unchanged ?? []);

    static (IReadOnlyList<int>, IReadOnlyList<int>, IReadOnlyList<int>, IReadOnlyList<int>, IReadOnlySet<int>) Placed(
        IReadOnlyList<(int Over, IReadOnlyList<int> Needs)> steps, Computations again, IReadOnlyList<(int Step, bool IsOfEvery)> unchanged)
    {
        var input = new PassPlacing.Input();
        var all = input.Equation.AddRange([.. steps.Select((s, i) => new Equation(i, s.Over))]);
        for (var i = 0; i < steps.Count; i++) input.Need.AddRange([.. steps[i].Needs.Select(n => new Need(all[i], all[n]))]);
        input.Equations.Add(new(all));
        input.StepRule.AddRange([.. again.Rules.Select(r => new StepRule(all[r.Step], r.Rule))]);
        input.StepFact.AddRange([.. again.Facts.Select(f => new StepFact(all[f.Step], f.Fact))]);
        input.Again.AddRange([.. again.Again.Select((a, i) => new Again(i, a.Rule, a.Fact))]);
        input.Unchanged.AddRange([.. unchanged.Select(u => new Unchanged(all[u.Step], u.IsOfEvery))]);
        var result = OwnRules.Finish(options => PassPlacing.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var levels = new int[steps.Count];
        foreach (var level in output.Level) levels[level.Step.Index] = level.Number;
        var with = Enumerable.Range(0, steps.Count).ToArray();
        foreach (var same in output.PassWith) with[same.Step.Index] = same.First.Index;
        return (levels, [.. output.StepOrder.OrderBy(o => o.Number).Select(o => o.Step.Index)], [.. output.ReadBetter.Where(r => r.Is).Select(r => r.Number).Order()], with, output.StaysAsItWas.Select(s => s.Step.Index).ToHashSet());
    }
}
