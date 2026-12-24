using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>Has Canopy's own rules put the steps of a pipeline into passes, as few as possible.</summary>
static class Fused
{
    /// <summary>How many steps must be finished one after another before each. Steps over the same rows with the same number are one pass.</summary>
    /// <param name="steps">For each step the number of the rows it goes over, or -1, and the steps that it needs, which come before it.</param>
    /// <param name="again">What steps compute again: for each the steps that do so, and those that make it for others.</param>
    /// <returns>The numbers, of what is computed again that which had better be read, and for each step the first of its pass.</returns>
    public static (IReadOnlyList<int> Levels, IReadOnlyList<int> ToRead, IReadOnlyList<int> With) Levels(IReadOnlyList<(int Over, IReadOnlyList<int> Needs)> steps, IReadOnlyList<(IReadOnlyList<int> Steps, IReadOnlyList<int> Makers)> again) =>
        steps.Count == 0 ? ([], [], []) : Levels(steps, again, isExact: true) ?? Levels(steps, again, isExact: false) ?? throw new InvalidOperationException("Canopy's own rules did not finish.");

    static (IReadOnlyList<int>, IReadOnlyList<int>, IReadOnlyList<int>)? Levels(
        IReadOnlyList<(int Over, IReadOnlyList<int> Needs)> steps, IReadOnlyList<(IReadOnlyList<int> Steps, IReadOnlyList<int> Makers)> again, bool isExact)
    {
        var input = new PassPlacing.Input();
        var all = input.Equation.AddRange([.. steps.Select((s, i) => new Equation(i, s.Over))]);
        for (var i = 0; i < steps.Count; i++) input.Need.AddRange([.. steps[i].Needs.Select(n => new Need(all[i], all[n]))]);
        input.Equations.Add(new(all, isExact));
        foreach (var (number, (readers, makers)) in again.Index()) input.Recomputed.AddRange([.. readers.SelectMany(r => makers.Select(m => new Recomputed(number, all[r], all[m])))]);
        var result = OwnRules.Finish(options => PassPlacing.Run(input, Device.SingleCore, options), isExact ? Fusing.ExactWithin(steps.Count) : null);
        if (result.Output is not { } output) return isExact && result.Status == RunStatus.NeedsMoreRoom ? null : throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var levels = new int[steps.Count];
        foreach (var level in output.Level) levels[level.Step.Index] = level.Number;
        var with = Enumerable.Range(0, steps.Count).ToArray();
        foreach (var same in output.PassWith) with[same.Step.Index] = same.First.Index;
        var worthIt = output.IsWorthIt.Select(w => w.Number).ToHashSet();
        return (levels, [.. again.Index().Where(a => a.Item.Steps.Count > 0 && a.Item.Makers.Count > 0 && !worthIt.Contains(a.Index)).Select(a => a.Index)], with);
    }
}
