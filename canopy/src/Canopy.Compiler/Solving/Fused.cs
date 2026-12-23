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
    public static IReadOnlyList<int> Levels(IReadOnlyList<(int Over, IReadOnlyList<int> Needs)> steps) =>
        steps.Count == 0 ? [] : Levels(steps, isExact: true) ?? Levels(steps, isExact: false) ?? throw new InvalidOperationException("Canopy's own rules did not finish.");

    static IReadOnlyList<int>? Levels(IReadOnlyList<(int Over, IReadOnlyList<int> Needs)> steps, bool isExact)
    {
        var input = new PassPlacing.Input();
        var all = input.Equation.AddRange([.. steps.Select((s, i) => new Equation(i, s.Over))]);
        for (var i = 0; i < steps.Count; i++) input.Need.AddRange([.. steps[i].Needs.Select(n => new Need(all[i], all[n]))]);
        input.Equations.Add(new(all, isExact));
        var result = PassPlacing.Run(input, Device.SingleCore, new RunOptions { Memory = isExact ? MostMemory(steps.Count) : null });
        if (result.Output is not { } output) return isExact && result.Status == RunStatus.NeedsMoreRoom ? null : throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var levels = new int[steps.Count];
        foreach (var level in output.Level) levels[level.Step.Index] = level.Number;
        return levels;
    }
}
