using System.Numerics;
using System.Runtime.CompilerServices;

namespace Canopy.Cpu;

/// <summary>
/// Gives entries back by rank, the lowest first, if none is ever added below the last one that was taken. Entries whose rank is
/// less than a window above that one have a bucket for each rank, which they go into once and come out of once (Dial,
/// "Algorithm 360: Shortest-Path Forest with Topological Ordering", 1969). What a value gets on its way is mostly small, and then
/// that is all of them. All of a bucket have one rank, so an entry only says which place it is for, and a bucket is gone through where it is. The others wait in
/// a radix heap, whose buckets hold the entries whose rank first differs from the last
/// one taken from it at the same bit, so each moves at most 32 times (Ahuja, Mehlhorn, Orlin and Tarjan, "Faster Algorithms
/// for the Shortest Path Problem", 1990).
/// </summary>
/// <param name="isLargest">Whether the largest word has the lowest rank.</param>
sealed class MonotoneQueue(bool isLargest, int[][] words, int most = int.MaxValue)
{
    /// <summary>How many ranks have a bucket of their own, a power of two.</summary>
    const int Window = 1 << 12;

    /// <summary>Buckets that have entries begin with room for so many.</summary>
    const int Least = 16;

    // An entry has the number of its fact in its high half, and its place in the low one.
    readonly long[][] near = new long[Window][];
    readonly int[] counts = new int[Window];

    /// <summary>A bit for each of these buckets that has entries.</summary>
    readonly ulong[] filled = new ulong[Window / 64];

    readonly List<(int Fact, long Entry)>[] far = [.. Enumerable.Range(0, 33).Select(_ => new List<(int, long)>())];

    /// <summary>The rank that was taken last, whose bucket is gone through, the one by which the radix heap is divided, and the lowest one in it.</summary>
    uint current, divided, lowestFar = uint.MaxValue;

    /// <summary>How many entries of the bucket that is gone through have been taken. It may still get others.</summary>
    int taken;

    int nearCount, farCount;

    /// <summary>What to ask the cache for ahead of the rows that are taken.</summary>
    public NextRows Next { get; } = new();

    public int Count => nearCount - taken + farCount;

    /// <summary>Begins again from the lowest rank there is, when nothing waits any more.</summary>
    public void Begin()
    {
        Leave();
        (current, divided, lowestFar) = (0, 0, uint.MaxValue);
    }

    /// <summary>How many times it has gone on to entries that waited.</summary>
    public int Turns { get; private set; }

    /// <summary>
    /// Takes the next of the best entries. One whose place has a better value since it was added is left out, as that one waits
    /// for itself. It gives nothing once more wait than it is for.
    /// </summary>
    public bool Take(out int fact, out int place)
    {
        while (true)
        {
            var at = (int)(current & (Window - 1));
            if (taken < counts[at])
            {
                var (bucket, count, word, isAsking) = (near[at], counts[at], isLargest ? ~current : current, Next.IsAsking);
                do
                {
                    if (isAsking && taken + NextRows.Near < count)
                    {
                        var close = bucket[taken + NextRows.Near];
                        Next.AskNear((int)(close >> 32), (int)close);
                        if (taken + NextRows.Far < count && bucket[taken + NextRows.Far] is var further) Next.AskFar((int)(further >> 32), (int)further, words[(int)(further >> 32)]);
                    }

                    var entry = bucket[taken++];
                    (fact, place) = ((int)(entry >> 32), (int)entry);
                    var held = words[fact];
                    if (held.Length == 0 || (uint)held[place] == word) return true;
                }
                while (taken < count);
            }

            Leave();
            if (Count == 0 || Count > most)
            {
                (fact, place) = (0, 0);
                return false;
            }

            GoOn();
            Turns++;
        }
    }

    uint RankOf(long entry) => isLargest ? ~(uint)entry : (uint)entry;

    public void Add(int fact, long entry)
    {
        var rank = RankOf(entry);
        if (rank - current < Window)
        {
            AddNear(rank, (long)fact << 32 | (uint)BestFirst.PlaceOf(entry));
            return;
        }

        farCount++;
        lowestFar = Math.Min(lowestFar, rank);
        Place(fact, entry);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    void AddNear(uint rank, long entry)
    {
        var at = (int)(rank & (Window - 1));
        ref var count = ref counts[at];
        var bucket = near[at];
        if (bucket is null || count == bucket.Length) bucket = Longer(at);
        if (count == 0) filled[at >> 6] |= 1UL << at;
        bucket[count++] = entry;
        nearCount++;
    }

    long[] Longer(int at)
    {
        Array.Resize(ref near[at], Math.Max(Least, 2 * counts[at]));
        return near[at];
    }

    void Place(int fact, long entry) => far[32 - BitOperations.LeadingZeroCount(RankOf(entry) ^ divided)].Add((fact, entry));

    /// <summary>Everything that is still there of each fact, in no order. All other cores wait for this, so it goes along the buckets that have anything and copies.</summary>
    public List<long>[] Rest(int facts)
    {
        List<long>[] rest = [.. Enumerable.Range(0, facts).Select(_ => new List<long>(facts == 1 ? Count : 0))];
        for (var word = 0; word < filled.Length; word++)
            for (var left = filled[word]; left != 0; left &= left - 1)
            {
                var at = 64 * word + BitOperations.TrailingZeroCount(left);
                var rank = current + ((uint)at - current & (Window - 1));
                var (value, bucket) = (isLargest ? ~rank : rank, near[at]);
                for (var i = rank == current ? taken : 0; i < counts[at]; i++) rest[(int)(bucket[i] >> 32)].Add(BestFirst.Entry((int)bucket[i], value));
            }

        foreach (var bucket in far)
            foreach (var (fact, entry) in bucket)
                rest[fact].Add(entry);
        return rest;
    }

    /// <summary>Empties the bucket that has been gone through.</summary>
    void Leave()
    {
        var at = (int)(current & (Window - 1));
        nearCount -= counts[at];
        (counts[at], taken) = (0, 0);
        filled[at >> 6] &= ~(1UL << at);
    }

    /// <summary>Goes on to the lowest rank that anything waits with.</summary>
    void GoOn()
    {
        var first = nearCount > 0 ? Lowest() : uint.MaxValue;
        if (farCount > 0 && (nearCount == 0 || lowestFar <= first))
        {
            first = lowestFar;
            current = first;
            TakeFar();
        }

        current = first;
    }

    /// <summary>The lowest rank that has a bucket with entries.</summary>
    uint Lowest()
    {
        var from = (int)(current & (Window - 1));
        var word = from >> 6;
        var bits = filled[word] & ~0UL << from;
        for (var i = 0; bits == 0; i++) bits = filled[(word = (word + 1) % filled.Length)];
        var at = 64 * word + BitOperations.TrailingZeroCount(bits);
        return current + (uint)((at - from) & (Window - 1));
    }

    /// <summary>Puts the entries of the lowest rank of the radix heap into the bucket of that rank, which is the current one.</summary>
    void TakeFar()
    {
        // All that are left are above the rank by which they are divided, so none has it yet, and those of the first bucket that has any go to buckets before it.
        var first = Array.FindIndex(far, b => b.Count > 0);
        divided = lowestFar;
        foreach (var (fact, entry) in far[first]) Place(fact, entry);
        far[first].Clear();
        foreach (var (fact, entry) in far[0]) AddNear(divided, (long)fact << 32 | (uint)BestFirst.PlaceOf(entry));
        farCount -= far[0].Count;
        far[0].Clear();
        lowestFar = uint.MaxValue;
        if (farCount == 0) return;
        foreach (var (_, entry) in far[Array.FindIndex(far, b => b.Count > 0)]) lowestFar = Math.Min(lowestFar, RankOf(entry));
    }
}
