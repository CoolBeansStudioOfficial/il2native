namespace Canopy.Compiler;

/// <summary>Runs Canopy's own rules.</summary>
static class OwnRules
{
    /// <summary>The most memory that a run of Canopy's own rules is given.</summary>
    const long MostMemory = 4L << 30;

    /// <summary>
    /// Runs until the run is done, as any host should: again if a repeat was left unfinished, because a graphics card records so many
    /// rounds beforehand and each run that needs more records more the next time, and again with more memory if a run says how much it
    /// lacked.
    /// </summary>
    /// <param name="exact">All the memory that the run may take, if more would not do.</param>
    public static RunResult<O> Finish<O>(Func<RunOptions, RunResult<O>> run, long? exact = null) where O : class
    {
        var room = 128L << 20;
        var options = new RunOptions { Memory = exact };
        while (true)
        {
            var result = run(options);
            if (result.Status == RunStatus.NeedsMoreRounds) continue;
            if (result.Status != RunStatus.NeedsMoreRoom || exact is not null || result.MemoryNeeded > MostMemory || room >= MostMemory) return result;

            // What is needed is known only as far as the run came, so this grows at least twice each time.
            room = Math.Min(MostMemory, Math.Max(result.MemoryNeeded, 2 * room));
            options = new() { Memory = room };
        }
    }
}
