using System.Numerics;

namespace Canopy.Cpu;

/// <summary>
/// Gives entries back by rank, the lowest first, if none is ever added below the last one that was taken. A bucket holds the
/// entries whose rank first differs from that one at the same bit, so each entry moves at most 32 times and nothing is compared
/// with anything but the lowest (Ahuja, Mehlhorn, Orlin and Tarjan, "Faster Algorithms for the Shortest Path Problem", 1990).
/// </summary>
/// <param name="isLargest">Whether the largest word has the lowest rank.</param>
sealed class RadixHeap(bool isLargest)
{
    readonly List<(int Fact, long Entry)>[] buckets = [.. Enumerable.Range(0, 33).Select(_ => new List<(int, long)>())];
    uint last;

    public int Count { get; private set; }

    uint RankOf(long entry) => isLargest ? ~(uint)entry : (uint)entry;

    public void Add(int fact, long entry)
    {
        Count++;
        Place(fact, entry);
    }

    void Place(int fact, long entry) => buckets[32 - BitOperations.LeadingZeroCount(RankOf(entry) ^ last)].Add((fact, entry));

    /// <summary>Everything that is still there, in no order.</summary>
    public IEnumerable<(int Fact, long Entry)> Rest => buckets.SelectMany(b => b);

    /// <summary>All entries of the lowest rank there is, or none. They are valid until the next call.</summary>
    public List<(int Fact, long Entry)> Take(List<(int Fact, long Entry)> result)
    {
        result.Clear();
        if (buckets[0].Count == 0)
        {
            var first = Array.FindIndex(buckets, b => b.Count > 0);
            if (first < 0) return result;
            var lowest = uint.MaxValue;
            foreach (var (_, entry) in buckets[first]) lowest = Math.Min(lowest, RankOf(entry));
            last = lowest;
            foreach (var (fact, entry) in buckets[first]) Place(fact, entry);
            buckets[first].Clear();
        }

        result.AddRange(buckets[0]);
        buckets[0].Clear();
        Count -= result.Count;
        return result;
    }
}
