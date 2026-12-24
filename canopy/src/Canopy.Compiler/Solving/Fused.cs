using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>Has Canopy's own rules put the steps of a pipeline into passes, as few as possible.</summary>
static class Fused
{
    /// <summary>
    /// What the search for the best order may take: enough for all that steps need, and for some thousand states. IL2Native's front end
    /// has 17. Only steps that wait for each other in many ways at once take more, and no search could go through all of those.
    /// </summary>
    static long MostMemory(int steps) => (1 << 19) + 64L * steps * steps;

    /// <summary>How many steps must be finished one after another before each. Steps over the same rows with the same number are one pass.</summary>
    /// <param name="steps">For each step the number of the rows it goes over, or -1, and the steps that it needs, which come before it.</param>
    /// <param name="again">What steps compute again: for each the steps that do so, and those that make it for others.</param>
    /// <returns>The numbers, and of what is computed again that which had better be read.</returns>
    public static (IReadOnlyList<int> Levels, IReadOnlyList<int> ToRead) Levels(IReadOnlyList<(int Over, IReadOnlyList<int> Needs)> steps, IReadOnlyList<(IReadOnlyList<int> Steps, IReadOnlyList<int> Makers)> again) =>
        steps.Count == 0 ? ([], []) : Levels(steps, again, isExact: true) ?? Levels(steps, again, isExact: false) ?? throw new InvalidOperationException("Canopy's own rules did not finish.");

    static (IReadOnlyList<int>, IReadOnlyList<int>)? Levels(
        IReadOnlyList<(int Over, IReadOnlyList<int> Needs)> steps, IReadOnlyList<(IReadOnlyList<int> Steps, IReadOnlyList<int> Makers)> again, bool isExact)
    {
        var input = new PassPlacing.Input();
        var all = input.Equation.AddRange([.. steps.Select((s, i) => new Equation(i, s.Over))]);
        for (var i = 0; i < steps.Count; i++) input.Need.AddRange([.. steps[i].Needs.Select(n => new Need(all[i], all[n]))]);
        input.Equations.Add(new(all, isExact));
        foreach (var (number, (readers, makers)) in again.Index()) input.Recomputed.AddRange([.. readers.SelectMany(r => makers.Select(m => new Recomputed(number, all[r], all[m])))]);
        var result = OwnRules.Finish(options => PassPlacing.Run(input, Device.SingleCore, options), isExact ? MostMemory(steps.Count) : null);
        if (result.Output is not { } output) return isExact && result.Status == RunStatus.NeedsMoreRoom ? null : throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var levels = new int[steps.Count];
        foreach (var level in output.Level) levels[level.Step.Index] = level.Number;
        var worthIt = output.IsWorthIt.Select(w => w.Number).ToHashSet();
        return (levels, [.. again.Index().Where(a => a.Item.Steps.Count > 0 && a.Item.Makers.Count > 0 && !worthIt.Contains(a.Index)).Select(a => a.Index)]);
    }
}
