namespace Canopy.Compiler;

/// <summary>Runs Canopy's own rules.</summary>
static class OwnRules
{
    // Two of the compiler's repeats give the lines of a table of its own, up to a bound. A line past it would be left out without a word.
    static OwnRules()
    {
        foreach (var passage in Enum.GetValues<Rules.Passage>())
            if (Rules.Equating.LengthOf(passage) > Rules.Equating.Most + 1) throw new InvalidOperationException($"Equating.Most is too small for the passage {passage}.");
        foreach (var shape in Enum.GetValues<Rules.PartShape>())
            if (Rules.Rewording.LengthOf(shape) > Rules.Rewording.Most + 1) throw new InvalidOperationException($"Rewording.Most is too small for a part of shape {shape}.");
    }

    /// <summary>The most memory that a run of Canopy's own rules is given.</summary>
    const long MostMemory = 4L << 30;

    /// <summary>
    /// Runs until the run is done, as any host should: again if a repeat was left unfinished, because a graphics card records so many
    /// rounds beforehand and each run that needs more records more the next time, and again with more memory if a run says how much it
    /// lacked.
    /// </summary>
    public static RunResult<O> Finish<O>(Func<RunOptions, RunResult<O>> run) where O : class
    {
        var room = 128L << 20;
        var options = new RunOptions();
        while (true)
        {
            var result = run(options);
            if (result.Status == RunStatus.NeedsMoreRounds) continue;
            if (result.Status != RunStatus.NeedsMoreRoom || result.MemoryNeeded > MostMemory || room >= MostMemory) return result;

            // What is needed is known only as far as the run came, so this grows at least twice each time.
            room = Math.Min(MostMemory, Math.Max(result.MemoryNeeded, 2 * room));
            options = new() { Memory = room };
        }
    }
}
