namespace Canopy.Cpu;

/// <summary>
/// Lets a repeat go on with its best values first, where no value can lead to a better one. Then most values are final when
/// they are gone on with, and not each of them again and again as it improves. The others wait in buckets, each with worse
/// values than the one before it. Once nothing better is left, the next bucket is gone on with as a whole, because the cores
/// need enough to do. Each place is put into a bucket about once, so the order costs no more than what it orders.
/// </summary>
/// <remarks>
/// What waits is a place in the high half of a number and the word of its value in the low one. So nothing has to be looked
/// up until its turn comes, and it counts only if the place still has that value. Otherwise a better one has come since,
/// which waits for itself.
/// </remarks>
/// <param name="facts">How many facts the repeat has.</param>
/// <param name="valueOf">The word of a fact's value at a place.</param>
/// <param name="isOrdered">Whether the best come first. Otherwise all that is new is next.</param>
/// <param name="few">
/// The fewest places that are worth going on with together. Whoever takes more at once goes on with worse values among them,
/// some of which get better and are gone on with again, and whoever takes fewer pays more often for what each time costs
/// (Meyer and Sanders 2003, for the width of a bucket). A repeat whose kernels, table and choice are all run again each time
/// pays much for that.
/// </param>
sealed class BestFirst(int facts, Func<int, int, uint> valueOf, bool isLargest, bool isOrdered, Workers workers, int few = BestFirst.Few)
{
    /// <summary>How many places say where buckets should end, and how many buckets one is divided into at a time.</summary>
    const int Samples = 1024, MostBuckets = 32;

    /// <summary>The fewest places for a kernel that lets facts spread, which is all that runs for them.</summary>
    const int Few = 128;

    /// <summary>From how many places on other cores are worth waking.</summary>
    const int Together = 1024;

    readonly int enough = workers.Count == 1 ? few : 1024 * workers.Count;

    /// <summary>What waits, the best first.</summary>
    readonly List<Bucket> buckets = [];

    /// <summary>Values up to this one are gone on with at once.</summary>
    uint limit = isOrdered ? 0 : uint.MaxValue;

    /// <param name="Limit">No value in it is worse.</param>
    sealed record Bucket(uint Limit, List<long>[] Entries)
    {
        public int Count => Entries.Sum(e => e.Count);
    }

    public static long Entry(int place, uint word) => (long)place << 32 | word;

    public static int PlaceOf(long entry) => (int)(entry >> 32);

    Bucket NewBucket(uint worst) => new(worst, [.. Enumerable.Range(0, facts).Select(_ => new List<long>())]);

    uint RankOf(long entry) => isLargest ? ~(uint)entry : (uint)entry;

    /// <summary>The places of each fact to go on with now, given what is new.</summary>
    public int[][] Choose(IReadOnlyList<long[]> given)
    {
        var near = new int[facts][];
        for (var f = 0; f < facts; f++) near[f] = Divide(f, given[f]);
        while (buckets.Count > 0)
        {
            // Few places are not worth waking the other cores for. If the next bucket is, it comes along.
            var (now, next) = (near.Sum(n => n.Length), buckets[0]);
            if (now > 0 && (now >= few * workers.Count || next.Count < Together || workers.Count == 1)) break;
            buckets.RemoveAt(0);
            var count = next.Count;

            // Dividing a bucket may leave a part of it empty.
            if (count == 0) continue;
            if (count > 2 * few && Limits(next, count) is { Count: > 1 } limits)
            {
                buckets.InsertRange(0, limits.Select(NewBucket));
                for (var f = 0; f < facts; f++)
                    foreach (var entry in next.Entries[f])
                        Wait(f, entry);
                continue;
            }

            // The last bucket has no limit of its own, and what comes later may still be better than what is in it.
            limit = next.Entries.SelectMany(e => e).Max(RankOf);
            for (var f = 0; f < facts; f++) near[f] = [.. near[f], .. Divide(f, next.Entries[f].ToArray())];
        }

        return near;
    }

    /// <summary>Finds which places to go on with, and lets the others wait.</summary>
    int[] Divide(int fact, long[] entries)
    {
        var (near, later) = (new List<int>[workers.PartsOf(entries.Length)], new List<long>[workers.PartsOf(entries.Length)]);
        workers.For(entries.Length, (part, from, to) =>
        {
            var (now, rest) = (near[part] = new(to - from), later[part] = []);
            for (var i = from; i < to; i++)
            {
                if (RankOf(entries[i]) > limit) rest.Add(entries[i]);
                else if (valueOf(fact, (int)(entries[i] >> 32)) == (uint)entries[i]) now.Add((int)(entries[i] >> 32));
            }
        });
        foreach (var part in later)
            foreach (var entry in part)
                Wait(fact, entry);
        var before = new long[near.Length];
        for (var i = 0; i < near.Length; i++) before[i] = near[i].Count;
        var all = GC.AllocateUninitializedArray<int>((int)Workers.Accumulate(before));
        workers.In(near.Length > 1).Each(near.Length, i => near[i].CopyTo(all, (int)before[i]));
        return all;
    }

    void Wait(int fact, long entry)
    {
        var rank = RankOf(entry);
        if (buckets.Count == 0 || buckets[^1].Limit < rank) buckets.Add(NewBucket(uint.MaxValue));
        var (low, high) = (0, buckets.Count - 1);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (buckets[middle].Limit < rank) low = middle + 1;
            else high = middle;
        }

        buckets[low].Entries[fact].Add(entry);
    }

    /// <summary>
    /// Where to divide a bucket, so that each part has enough for the cores, but not more than a part of all that waits, because
    /// what is gone on with together is not in order. The last limit is the bucket's own.
    /// </summary>
    List<uint> Limits(Bucket bucket, int count)
    {
        var ranks = new List<uint>();
        for (var f = 0; f < facts; f++)
            for (var i = 0L; i < bucket.Entries[f].Count; i += Math.Max(count / Samples, 1))
                ranks.Add(RankOf(bucket.Entries[f][(int)i]));
        ranks.Sort();
        var parts = Math.Clamp(count / Math.Clamp(count / 4, few, Math.Max(few, enough)), 2, MostBuckets);
        var limits = new List<uint>();
        for (var i = 1; i < parts; i++)
        {
            var end = ranks[(int)((long)ranks.Count * i / parts)];
            if ((limits.Count == 0 || end > limits[^1]) && end < bucket.Limit) limits.Add(end);
        }

        limits.Add(bucket.Limit);
        return limits;
    }
}
