using System.Diagnostics;
using Canopy;

/// <summary>A run as choosing times it, for the programs that are there and those that it makes.</summary>
public static class Once
{
    /// <summary>What runs a program once and says how many milliseconds that took.</summary>
    public static Func<double> Of<O>(Func<RunOptions, RunResult<O>> run, string program, Device device) where O : class
    {
        var options = new RunOptions();
        return () =>
        {
            var start = Stopwatch.GetTimestamp();
            RunResult<O> result;
            var tries = 0;
            do
            {
                (result, tries) = (run(options), tries + 1);

                // A card is given what the run says it needs, and the runs after it keep that.
                if (result.Next is { } next) options = next;
                else if (result.Status == RunStatus.NeedsMoreRoom) options = new() { Memory = result.MemoryNeeded + result.MemoryNeeded / 4 };
            }
            while (result.Status is RunStatus.NeedsMoreRounds or RunStatus.NeedsMoreRoom && tries < 20);
            if (result.Status != RunStatus.Done) throw new InvalidOperationException($"{program} on {device.Name}: {result.Status} {result.Problem}");
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        };
    }
}
