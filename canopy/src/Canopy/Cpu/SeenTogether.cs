namespace Canopy.Cpu;

/// <summary>
/// How many keys there are among the rows of one result, as several cores see it together. A core alone cannot tell where keys come in a sequence:
/// it meets none again until the sequence is over. Cores begin at places far from each other, so what one has not met, another one has. Each that would
/// stop folding shows its rows; once those shown are as many as a sample needs, the one that shows the last of them counts their keys.
/// </summary>
/// <param name="rows">About how many rows there are.</param>
sealed class SeenTogether(int rows, Workers workers)
{
    readonly List<CpuRows> shown = [];
    long count;
    long keys = -1;

    /// <summary>How many keys there are, or a negative number for as long as too few rows have been shown.</summary>
    public long Show(CpuRows core)
    {
        if (Volatile.Read(ref keys) >= 0) return keys;
        CpuRows[] all;
        lock (shown)
        {
            if (keys >= 0 || core.IsShown) return keys;
            core.IsShown = true;
            shown.Add(core.Copy());
            count += core.Count;
            if (count < CpuRows.SampleOf(rows)) return -1;
            all = [.. shown];

            // Others go on while the keys are counted.
            count = long.MinValue / 2;
        }

        Volatile.Write(ref keys, CpuRows.CountShown(all, rows, workers.In(false)));
        foreach (var one in all) one.GiveBack();
        return keys;
    }
}
