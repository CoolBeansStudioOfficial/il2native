using System.Numerics;

namespace Canopy.Cpu;

/// <summary>
/// Gives entries back by rank, the lowest first, if none is ever added below the last one that was taken. Entries whose rank is
/// less than a window above that one have a bucket for each rank, which they go into once and come out of once (Dial,
/// "Algorithm 360: Shortest-Path Forest with Topological Ordering", 1969). What a value gets on its way is mostly small, and then
/// that is all of them. The others wait in a radix heap, whose buckets hold the entries whose rank first differs from the last
/// one taken from it at the same bit, so each moves at most 32 times (Ahuja, Mehlhorn, Orlin and Tarjan, "Faster Algorithms
/// for the Shortest Path Problem", 1990).
/// </summary>
/// <param name="isLargest">Whether the largest word has the lowest rank.</param>
sealed class MonotoneQueue(bool isLargest)
{
    /// <summary>How many ranks have a bucket of their own, a power of two.</summary>
    const int Window = 1 << 12;

    readonly List<(int Fact, long Entry)>?[] near = new List<(int, long)>?[Window];

    /// <summary>A bit for each of these buckets that has entries.</summary>
    readonly ulong[] filled = new ulong[Window / 64];

    readonly List<(int Fact, long Entry)>[] far = [.. Enumerable.Range(0, 33).Select(_ => new List<(int, long)>())];

    /// <summary>The rank that was taken last, the one by which the radix heap is divided, and the lowest one in it.</summary>
    uint current, divided, lowestFar = uint.MaxValue;

    int nearCount, farCount;

    public int Count => nearCount + farCount;

    uint RankOf(long entry) => isLargest ? ~(uint)entry : (uint)entry;

    public void Add(int fact, long entry)
    {
        var rank = RankOf(entry);
        if (rank - current < Window)
        {
            AddNear(rank, fact, entry);
            return;
        }

        farCount++;
        lowestFar = Math.Min(lowestFar, rank);
        Place(fact, entry);
    }

    void AddNear(uint rank, int fact, long entry)
    {
        var at = (int)(rank & (Window - 1));
        var bucket = near[at] ??= [];
        if (bucket.Count == 0) filled[at >> 6] |= 1UL << at;
        bucket.Add((fact, entry));
        nearCount++;
    }

    void Place(int fact, long entry) => far[32 - BitOperations.LeadingZeroCount(RankOf(entry) ^ divided)].Add((fact, entry));

    /// <summary>Everything that is still there, in no order.</summary>
    public IEnumerable<(int Fact, long Entry)> Rest => near.Where(b => b is not null).SelectMany(b => b!).Concat(far.SelectMany(b => b));

    /// <summary>All entries of the lowest rank there is, or none. They are valid until the next call.</summary>
    public List<(int Fact, long Entry)> Take(List<(int Fact, long Entry)> result)
    {
        result.Clear();
        var first = nearCount > 0 ? Next() : 0;
        if (farCount > 0 && (nearCount == 0 || lowestFar <= first))
        {
            TakeFar(result);
            if (nearCount == 0 || current != first) return result;
        }

        if (nearCount == 0) return result;
        current = first;
        var at = (int)(first & (Window - 1));
        var bucket = near[at]!;
        result.AddRange(bucket);
        nearCount -= bucket.Count;
        bucket.Clear();
        filled[at >> 6] &= ~(1UL << at);
        return result;
    }

    /// <summary>The lowest rank that has a bucket with entries.</summary>
    uint Next()
    {
        var from = (int)(current & (Window - 1));
        var word = from >> 6;
        var bits = filled[word] & ~0UL << from;
        for (var i = 0; bits == 0; i++) bits = filled[(word = (word + 1) % filled.Length)];
        var at = 64 * word + BitOperations.TrailingZeroCount(bits);
        return current + (uint)((at - from) & (Window - 1));
    }

    /// <summary>Takes the entries of the lowest rank of the radix heap.</summary>
    void TakeFar(List<(int Fact, long Entry)> result)
    {
        if (far[0].Count == 0)
        {
            var first = Array.FindIndex(far, b => b.Count > 0);
            divided = lowestFar;
            foreach (var (fact, entry) in far[first]) Place(fact, entry);
            far[first].Clear();
        }

        current = divided;
        result.AddRange(far[0]);
        farCount -= far[0].Count;
        far[0].Clear();
        lowestFar = uint.MaxValue;
        if (farCount == 0) return;
        foreach (var (_, entry) in far[Array.FindIndex(far, b => b.Count > 0)]) lowestFar = Math.Min(lowestFar, RankOf(entry));
    }
}
